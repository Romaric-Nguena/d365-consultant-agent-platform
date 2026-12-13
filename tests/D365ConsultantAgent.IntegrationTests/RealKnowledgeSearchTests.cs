using System.Diagnostics;
using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.ControlPlane.Artifacts;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;
using D365ConsultantAgent.Jobs;
using D365ConsultantAgent.Knowledge;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-202 latency criterion on real environment data: snapshot the dev environment into the
/// knowledge base, then run structured searches under 500 ms each.
/// </summary>
[Trait("Category", "RequiresDataverse")]
[Collection("postgres")]
public class RealKnowledgeSearchTests
{
    private sealed class FakeTenant : ITenantContext
    {
        public string TenantSchema => "real_kn";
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

    private sealed class NoopGit : IGitSnapshotWriter
    {
        public Task<GitCommitResult> CommitAsync(string repoPath, string relativePath, string message, CancellationToken ct = default) =>
            Task.FromResult(new GitCommitResult(null, false));

        public Task CheckoutBranchAsync(string repoPath, string branch, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

    public Task<string?> TryPushAsync(string repoPath, string branch, CancellationToken ct = default) =>
        Task.FromResult<string?>(null);

    public Task CheckoutTicketBranchAsync(string repoPath, string branch, CancellationToken ct = default) =>
        CheckoutBranchAsync(repoPath, branch, ct);
    }

    private readonly PostgresContainerFixture _fixture;

    public RealKnowledgeSearchTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Searches_on_real_environment_data_stay_under_500ms()
    {
        var options = DataverseTestConfiguration.Load();
        using var gateway = new ServiceClientDataverseGateway(options);

        const string tenant = "real_kn";
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(tenant);
        await using var db = new ControlPlaneDbContext(
            ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, tenant));
        var store = new KnowledgeStore(db, TimeProvider.System);
        var workRoot = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N"));

        // Load the real environment into the knowledge base (no Git needed here).
        await new MetadataSnapshotService(
            gateway, store,
            new FileSystemArtifactStore(workRoot, new FakeTenant()),
            new NoopJournal(), new NoopUsage(), new NoopGit(),
            new SnapshotOptions(), TimeProvider.System).RunSnapshotAsync();

        // Structured searches on real data, each under 500 ms.
        (await TimedSearchAsync(store, new KnowledgeSearchQuery(Text: "account", ComponentType: "table")))
            .Should().Contain(h => h.Name == "account");

        (await TimedSearchAsync(store, new KnowledgeSearchQuery(ComponentType: "view", ParentTable: "account")))
            .Should().NotBeEmpty("every environment ships account views");

        // Cross query on real data: views referencing the account 'name' column.
        (await TimedSearchAsync(store, new KnowledgeSearchQuery(Text: "telephone1", ComponentType: "view")))
            .Should().NotBeEmpty("standard account views reference telephone1");

        var stopwatch = Stopwatch.StartNew();
        var definition = await store.GetComponentDefinitionAsync("table", "account");
        stopwatch.ElapsedMilliseconds.Should().BeLessThan(500);
        definition.Should().Contain("telephone1");
    }

    private static async Task<IReadOnlyList<KnowledgeSearchHit>> TimedSearchAsync(
        KnowledgeStore store, KnowledgeSearchQuery query)
    {
        var stopwatch = Stopwatch.StartNew();
        var hits = await store.SearchAsync(query);
        stopwatch.Stop();
        stopwatch.ElapsedMilliseconds.Should().BeLessThan(500, "acceptance criterion: < 500 ms on dev environment data");
        return hits;
    }
}
