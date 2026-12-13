using System.Text;
using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.ControlPlane.Artifacts;
using D365ConsultantAgent.ControlPlane.Repositories;
using D365ConsultantAgent.ControlPlane.Services;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-006: approvals are persisted with the plan hash, the plan lives as an artifact, the whole
/// chain is journaled and replayable in audit; the write gate refuses missing/tampered plans.
/// </summary>
[Collection("postgres")]
public class ApprovalServiceTests : IDisposable
{
    private sealed class FakeTenantContext : ITenantContext
    {
        public FakeTenantContext(string schema) => TenantSchema = schema;

        public string TenantSchema { get; }
    }

    private const string Tenant = "appr_a";
    private const string Plan = """{"workItem":"WI-8001","steps":[{"op":"create_column","table":"cts_invoice","column":"cts_delay"}]}""";

    private readonly PostgresContainerFixture _fixture;
    private readonly string _artifactRoot = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N"));

    public ApprovalServiceTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public void Dispose()
    {
        if (Directory.Exists(_artifactRoot))
        {
            Directory.Delete(_artifactRoot, recursive: true);
        }
    }

    private async Task<(ControlPlaneDbContext Db, ApprovalService Approvals, ActionLogStore Journal, FileSystemArtifactStore Artifacts, Run Run)> ArrangeAsync(string workItemId)
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);
        var db = new ControlPlaneDbContext(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, Tenant));
        var artifacts = new FileSystemArtifactStore(_artifactRoot, new FakeTenantContext(Tenant));
        var journal = new ActionLogStore(db);
        var approvals = new ApprovalService(db, artifacts, journal, TimeProvider.System);
        var run = await new RunLifecycleService(db, TimeProvider.System).StartRunAsync(workItemId);
        return (db, approvals, journal, artifacts, run);
    }

    [Fact]
    public async Task Approval_is_journaled_and_replayable_in_audit()
    {
        var (db, approvals, journal, artifacts, run) = await ArrangeAsync("WI-8001");
        await using var _ = db;

        var record = await approvals.RecordApprovalAsync(run.Id, ApprovalGate.G1, Plan, "consultant@consultancy.example");

        // Persisted row.
        record.PlanHash.Should().Be(PlanHash.Compute(Plan));
        db.Approvals.Single(a => a.RunId == run.Id).PlanHash.Should().Be(record.PlanHash);

        // Journaled (audit trail).
        var entries = await journal.GetByRunAsync(run.Id);
        var logged = entries.Should().ContainSingle(e => e.ToolName == "record_approval").Subject;
        logged.Actor.Should().Be("consultant@consultancy.example");
        logged.PayloadJson.Should().Contain(record.PlanHash);

        // Replayable: the archived plan re-hashes to the approved hash.
        await using var stream = await artifacts.OpenReadAsync(record.PlanArtifactRef);
        var archivedPlan = await new StreamReader(stream, Encoding.UTF8).ReadToEndAsync();
        archivedPlan.Should().Be(Plan);
        PlanHash.Compute(archivedPlan).Should().Be(record.PlanHash);
    }

    [Fact]
    public async Task Write_gate_refuses_then_accepts_in_code()
    {
        var (db, approvals, journal, _, run) = await ArrangeAsync("WI-8002");
        await using var _ = db;
        var planHash = PlanHash.Compute(Plan);

        // 1. No approval yet → refused and journaled.
        var noApproval = () => approvals.EnsureWriteAllowedAsync(run.Id, planHash, "create_column");
        (await noApproval.Should().ThrowAsync<ApprovalRequiredException>())
            .Which.Reason.Should().Contain("no approval");

        await approvals.RecordApprovalAsync(run.Id, ApprovalGate.G1, Plan, "consultant@consultancy.example");

        // 2. Tampered plan (different hash) → refused.
        var tamperedHash = PlanHash.Compute(Plan.Replace("cts_delay", "cts_backdoor"));
        var tampered = () => approvals.EnsureWriteAllowedAsync(run.Id, tamperedHash, "create_column");
        (await tampered.Should().ThrowAsync<ApprovalRequiredException>())
            .Which.Reason.Should().Contain("modified");

        // 3. Valid approval → passes.
        var valid = () => approvals.EnsureWriteAllowedAsync(run.Id, planHash, "create_column");
        await valid.Should().NotThrowAsync();

        // Both refusals were journaled with Outcome=Refused (security signal).
        var refusals = (await journal.GetByRunAsync(run.Id)).Where(e => e.Outcome == ActionOutcome.Refused);
        refusals.Should().HaveCount(2);
    }

    [Fact]
    public async Task Verify_approval_reports_the_mismatch_reason()
    {
        var (db, approvals, _, _, run) = await ArrangeAsync("WI-8003");
        await using var _ = db;

        (await approvals.VerifyApprovalAsync(run.Id, PlanHash.Compute(Plan)))
            .Should().BeEquivalentTo(new { Approved = false }, o => o.ExcludingMissingMembers());

        await approvals.RecordApprovalAsync(run.Id, ApprovalGate.G1, Plan, "consultant@consultancy.example");

        var ok = await approvals.VerifyApprovalAsync(run.Id, PlanHash.Compute(Plan));
        ok.Approved.Should().BeTrue();
        ok.Gate.Should().Be(ApprovalGate.G1);

        var mismatch = await approvals.VerifyApprovalAsync(run.Id, PlanHash.Compute("""{"other":true}"""));
        mismatch.Approved.Should().BeFalse();
        mismatch.Reason.Should().Contain("modified");
    }
}
