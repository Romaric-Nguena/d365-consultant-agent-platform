using System.Diagnostics;
using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.ControlPlane.Artifacts;
using D365ConsultantAgent.ControlPlane.Repositories;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;
using D365ConsultantAgent.Jobs;
using D365ConsultantAgent.Knowledge;
using FluentAssertions;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk.Messages;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-201 acceptance criteria on the real environment + real PostgreSQL: full snapshot under
/// 10 minutes, idempotent reload (second run = empty Git diff), exploitable diff after a
/// schema change.
/// </summary>
[Trait("Category", "RequiresDataverse")]
[Collection("postgres")]
public class RealMetadataSnapshotTests
{
    private sealed class FakeRuns : IRunLifecycleService
    {
        public required Run Run { get; init; }

        public Task<Run?> GetAsync(Guid runId, CancellationToken ct = default) =>
            Task.FromResult<Run?>(Run.Id == runId ? Run : null);

        public Task<Run> StartRunAsync(string w, RunType t = RunType.Bug, string? s = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Run> TransitionAsync(Guid r, RunState t, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeTenant : ITenantContext
    {
        public string TenantSchema => "real_meta";
    }

    private sealed class NoopJournal : IActionLogStore
    {
        public Task<ActionLogEntry> AppendAsync(ActionLogEntry e, CancellationToken ct = default) => Task.FromResult(e);

        public Task<IReadOnlyList<ActionLogEntry>> GetByRunAsync(Guid r, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ActionLogEntry>>([]);

        public Task<string?> LastWriteToolSinceAsync(DateTime d, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);
    }

    private sealed class NoopUsage : IUsageRecorder
    {
        public Task RecordAsync(UsageKind k, decimal q, string u, Guid? r = null, string? w = null, string? m = null, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private readonly PostgresContainerFixture _fixture;

    public RealMetadataSnapshotTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Full_snapshot_fast_idempotent_and_diffable()
    {
        var options = DataverseTestConfiguration.Load();
        using var client = new ServiceClient(DataverseConnectionStringBuilder.Build(options));
        client.IsReady.Should().BeTrue(client.LastError);
        using var gateway = new ServiceClientDataverseGateway(options);

        const string tenant = "real_meta";
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(tenant);

        var suffix = Random.Shared.Next(1000, 9999).ToString();
        var newTable = $"fft_meta{suffix}";
        var workRoot = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N"));
        var repoPath = Path.Combine(workRoot, "repo");
        Directory.CreateDirectory(repoPath);
        RunGit(repoPath, "init");

        try
        {
            await using var db = new ControlPlaneDbContext(
                ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, tenant));
            var service = new MetadataSnapshotService(
                gateway,
                new KnowledgeStore(db, TimeProvider.System),
                new FileSystemArtifactStore(Path.Combine(workRoot, "artifacts"), new FakeTenant()),
                new NoopJournal(),
                new NoopUsage(),
                new GitCliSnapshotWriter(),
                new SnapshotOptions { RepoPath = repoPath },
                TimeProvider.System);

            // 1. Full snapshot in < 10 minutes.
            var first = await service.RunSnapshotAsync();
            first.DurationSeconds.Should().BeLessThan(600, "criterion: full snapshot under 10 minutes");
            first.ComponentCount.Should().BeGreaterThan(300, "a real environment holds hundreds of components");
            first.GitChanged.Should().BeTrue();

            // 2. Idempotent: second run converges — same counts, empty Git diff.
            var second = await service.RunSnapshotAsync();
            second.ComponentCount.Should().Be(first.ComponentCount);
            second.GitChanged.Should().BeFalse("identical metadata must produce an empty Git diff");

            // 3. Exploitable diff: create a table, snapshot again, the diff names the new file.
            var run = new Run { WorkItemId = $"WI{suffix}" };
            var publisher = (await gateway.ListPublishersAsync()).First(p => p.UniqueName == "d365agenttest");
            var fix = $"FIX_FFT_WI{suffix}_meta";
            await gateway.CreateSolutionAsync(new DataverseSolutionSpec(fix, fix, publisher.Id, "F-201 E2E", "1.0.0"));
            run.FixSolutionUniqueName = fix;
            await new SchemaService(new FakeRuns { Run = run }, gateway, new NoopJournal(), new NoopUsage(), new NullProfileRepository())
                .CreateTableAsync(run.Id, new CreateTableInput(newTable, $"FF Meta {suffix}"));

            var third = await service.RunSnapshotAsync();
            third.GitChanged.Should().BeTrue("the schema change must surface in the snapshot");
            File.Exists(Path.Combine(repoPath, "metadata", "tables", $"{newTable}.json")).Should().BeTrue();
            third.ComponentCount.Should().BeGreaterThan(second.ComponentCount);

            TryDeleteSolution(client, fix);
        }
        finally
        {
            try
            {
                client.Execute(new DeleteEntityRequest { LogicalName = newTable });
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private static void RunGit(string repoPath, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = repoPath, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        p.WaitForExit();
    }

    private static void TryDeleteSolution(ServiceClient client, string? uniqueName)
    {
        if (uniqueName is null)
        {
            return;
        }

        try
        {
            var query = new Microsoft.Xrm.Sdk.Query.QueryExpression("solution")
            {
                ColumnSet = new Microsoft.Xrm.Sdk.Query.ColumnSet("solutionid"),
                Criteria =
                {
                    Conditions =
                    {
                        new Microsoft.Xrm.Sdk.Query.ConditionExpression(
                            "uniquename", Microsoft.Xrm.Sdk.Query.ConditionOperator.Equal, uniqueName),
                    },
                },
            };
            var record = client.RetrieveMultiple(query).Entities.FirstOrDefault();
            if (record is not null)
            {
                client.Delete("solution", record.Id);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
