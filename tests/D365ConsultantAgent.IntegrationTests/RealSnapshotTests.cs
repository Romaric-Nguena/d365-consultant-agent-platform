using System.Diagnostics;
using D365ConsultantAgent.ControlPlane.Artifacts;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;
using D365ConsultantAgent.Jobs;
using FluentAssertions;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-106 acceptance criterion on the real Dev environment: after a test run, the repo contains
/// unpacked before/after snapshots, the diff is readable and only holds the ticket's components.
/// Uses the real pac CLI unpack.
/// </summary>
[Trait("Category", "RequiresDataverse")]
public class RealSnapshotTests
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

    private sealed class NoopRunRepository : IRunRepository
    {
        public Task<Run> AddAsync(Run run, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Run?> GetAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<Run>> ListAsync(RunState? state = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task UpdateAsync(Run run, CancellationToken ct = default) => Task.CompletedTask;

        public Task DeleteAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeTenant : ITenantContext
    {
        public string TenantSchema => "real_snap";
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

    [Fact]
    public async Task Before_after_snapshots_diff_only_contains_ticket_components()
    {
        var options = DataverseTestConfiguration.Load();
        using var client = new ServiceClient(DataverseConnectionStringBuilder.Build(options));
        client.IsReady.Should().BeTrue(client.LastError);
        using var gateway = new ServiceClientDataverseGateway(options);

        var suffix = Random.Shared.Next(1000, 9999).ToString();
        var table = $"fft_snap{suffix}";
        var extraColumn = $"fft_extra{suffix}";
        var workRoot = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N"));
        var repoPath = Path.Combine(workRoot, "repo");
        string? fix = null;

        try
        {
            Directory.CreateDirectory(repoPath);
            RunGit(repoPath, "init");

            // Arrange: FIX + table through the tools.
            var run = new Run { WorkItemId = $"WI{suffix}" };
            var publisher = (await gateway.ListPublishersAsync()).First(p => p.UniqueName == "d365agenttest");
            fix = $"FIX_FFT_WI{suffix}_snap_e2e";
            await gateway.CreateSolutionAsync(new DataverseSolutionSpec(fix, fix, publisher.Id, "F-106 E2E", "1.0.0"));
            run.FixSolutionUniqueName = fix;
            var schema = new SchemaService(new FakeRuns { Run = run }, gateway, new NoopJournal(), new NoopUsage(), new NullProfileRepository());
            await schema.CreateTableAsync(run.Id, new CreateTableInput(table, $"FF Snap {suffix}"));

            var snapshots = new SolutionSnapshotService(
                new FakeRuns { Run = run },
                new NoopRunRepository(),
                gateway,
                new FileSystemArtifactStore(Path.Combine(workRoot, "artifacts"), new FakeTenant()),
                new NoopJournal(),
                new NoopUsage(),
                new PacSolutionUnpacker(new SnapshotOptions()),
                new GitCliSnapshotWriter(),
                new LocalWorkspace(repoPath),
                TimeProvider.System);

            // Before → modify (new column) → after.
            var before = await snapshots.SnapshotAsync(run.Id, "before");
            await schema.CreateColumnAsync(run.Id, new CreateColumnInput(table, extraColumn, "Extra", "text"));
            var after = await snapshots.SnapshotAsync(run.Id, "after");

            before.Changed.Should().BeTrue();
            after.Changed.Should().BeTrue();

            var beforeDir = Path.Combine(repoPath, "tickets", $"WI{suffix}", "before");
            var afterDir = Path.Combine(repoPath, "tickets", $"WI{suffix}", "after");
            Directory.Exists(beforeDir).Should().BeTrue();
            Directory.Exists(afterDir).Should().BeTrue();

            // Only the ticket's components: exactly our table in the unpacked entities.
            foreach (var dir in new[] { beforeDir, afterDir })
            {
                var entities = Directory.GetDirectories(Path.Combine(dir, "Entities")).Select(Path.GetFileName).ToList();
                entities.Should().ContainSingle("the FIX only holds the ticket's components")
                    .Which.Should().StartWith("fft_snap", "only the ticket's table is in the snapshot");
            }

            // Readable diff: the new column appears in after, not in before.
            ContainsText(beforeDir, extraColumn).Should().BeFalse();
            ContainsText(afterDir, extraColumn).Should().BeTrue("the diff must show the added column");
        }
        finally
        {
            TryDeleteSolution(client, fix);
            try
            {
                client.Execute(new DeleteEntityRequest { LogicalName = table });
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private static bool ContainsText(string directory, string needle) =>
        Directory.EnumerateFiles(directory, "*.xml", SearchOption.AllDirectories)
            .Any(f => File.ReadAllText(f).Contains(needle, StringComparison.OrdinalIgnoreCase));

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
            var query = new QueryExpression("solution")
            {
                ColumnSet = new ColumnSet("solutionid"),
                Criteria = { Conditions = { new ConditionExpression("uniquename", ConditionOperator.Equal, uniqueName) } },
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
