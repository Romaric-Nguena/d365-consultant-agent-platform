using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class FixPublishServiceTests
{
    private sealed class FakeRuns : IRunLifecycleService
    {
        public Run? Run { get; set; }

        public Task<Run?> GetAsync(Guid runId, CancellationToken ct = default) =>
            Task.FromResult(Run?.Id == runId ? Run : null);

        public Task<Run> StartRunAsync(string w, RunType t = RunType.Bug, string? s = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Run> TransitionAsync(Guid r, RunState t, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeGateway : DataverseGatewayStubBase
    {
        public Guid TableMetadataId { get; } = Guid.NewGuid();

        public Guid WebResourceId { get; } = Guid.NewGuid();

        public List<string> PublishedTables { get; } = [];

        public List<Guid> PublishedWebResources { get; } = [];

        public override Task<IReadOnlyList<SolutionComponentInfo>> GetSolutionComponentsAsync(string s, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SolutionComponentInfo>>(
            [
                new SolutionComponentInfo(TableMetadataId, 1, 1),
                new SolutionComponentInfo(Guid.NewGuid(), 2, null), // column: published with its table
                new SolutionComponentInfo(WebResourceId, 61, null),
            ]);

        public override Task<string> GetTableLogicalNameByMetadataIdAsync(Guid metadataId, CancellationToken ct = default) =>
            Task.FromResult(metadataId == TableMetadataId ? "cts_invoice" : throw new InvalidOperationException());

        public override Task PublishTableAsync(string tableLogicalName, CancellationToken ct = default)
        {
            PublishedTables.Add(tableLogicalName);
            return Task.CompletedTask;
        }

        public override Task PublishWebResourceAsync(Guid webResourceId, CancellationToken ct = default)
        {
            PublishedWebResources.Add(webResourceId);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeJournal : IActionLogStore
    {
        public List<ActionLogEntry> Entries { get; } = [];

        public Task<ActionLogEntry> AppendAsync(ActionLogEntry e, CancellationToken ct = default)
        {
            Entries.Add(e);
            return Task.FromResult(e);
        }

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
    public async Task Publish_is_scoped_to_the_fix_content()
    {
        var runs = new FakeRuns { Run = new Run { WorkItemId = "WI-1001", FixSolutionUniqueName = "FIX_CTS_WI1001_x" } };
        var gateway = new FakeGateway();
        var journal = new FakeJournal();
        var service = new FixPublishService(runs, gateway, journal, new NoopUsage());

        var result = await service.PublishFixAsync(runs.Run!.Id);

        result.PublishedTables.Should().ContainSingle().Which.Should().Be("cts_invoice");
        result.PublishedWebResources.Should().Be(1);
        gateway.PublishedTables.Should().ContainSingle();
        gateway.PublishedWebResources.Should().ContainSingle().Which.Should().Be(gateway.WebResourceId);
        journal.Entries.Should().ContainSingle(e => e.ToolName == "publish_customizations");
    }

    [Fact]
    public async Task Run_without_fix_is_refused()
    {
        var runs = new FakeRuns { Run = new Run { WorkItemId = "WI-1002" } };
        var service = new FixPublishService(runs, new FakeGateway(), new FakeJournal(), new NoopUsage());

        var act = () => service.PublishFixAsync(runs.Run!.Id);

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("create_fix_solution first");
    }
}
