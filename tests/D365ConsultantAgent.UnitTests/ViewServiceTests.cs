using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class ViewServiceTests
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
        public DataverseViewSpec? CreatedView { get; private set; }

        public (Guid Id, string FetchXml, string LayoutXml)? UpdatedView { get; private set; }

        public List<(int Type, Guid Id)> Adds { get; } = [];

        public List<string> Published { get; } = [];

        public Guid ViewId { get; } = Guid.NewGuid();

        public bool ViewIsManaged { get; set; }

        public override Task<DataverseTableInfo> GetTableInfoAsync(string tableLogicalName, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DataverseTableInfo(
                tableLogicalName, 10021, $"{tableLogicalName}id",
                [$"{tableLogicalName}id", "cts_name", "cts_delay", "createdon"]));

        public override Task<Guid> CreateViewAsync(DataverseViewSpec spec, CancellationToken cancellationToken = default)
        {
            CreatedView = spec;
            return Task.FromResult(ViewId);
        }

        public override Task<DataverseViewInfo> GetViewAsync(Guid viewId, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DataverseViewInfo(viewId, "Existing view", "cts_invoice", ViewIsManaged));

        public override Task UpdateViewAsync(Guid viewId, string fetchXml, string layoutXml, CancellationToken cancellationToken = default)
        {
            UpdatedView = (viewId, fetchXml, layoutXml);
            return Task.CompletedTask;
        }

        public override Task AddSolutionComponentAsync(string s, int componentType, Guid componentId, bool a, bool d, CancellationToken cancellationToken = default)
        {
            Adds.Add((componentType, componentId));
            return Task.CompletedTask;
        }

        public override Task PublishTableAsync(string tableLogicalName, CancellationToken cancellationToken = default)
        {
            Published.Add(tableLogicalName);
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

    private sealed class FakeUsage : IUsageRecorder
    {
        public int Count { get; private set; }

        public Task RecordAsync(UsageKind k, decimal q, string u, Guid? r = null, string? w = null, string? m = null, CancellationToken ct = default)
        {
            Count++;
            return Task.CompletedTask;
        }
    }

    private readonly FakeRuns _runs = new();
    private readonly FakeGateway _gateway = new();
    private readonly FakeJournal _journal = new();
    private readonly FakeUsage _usage = new();

    private ViewService CreateService() => new(_runs, _gateway, _journal, _usage);

    private Run ArrangeRunWithFix()
    {
        var run = new Run { WorkItemId = "WI-1001", FixSolutionUniqueName = "FIX_CTS_WI1001_delai_relance" };
        _runs.Run = run;
        return run;
    }

    [Fact]
    public async Task Create_view_builds_query_and_layout_server_side_then_publishes()
    {
        var run = ArrangeRunWithFix();

        var result = await CreateService().CreateViewAsync(run.Id,
            new CreateViewInput("CTS_Invoice", "Overdue invoices", ["cts_name", "cts_delay"]));

        _gateway.CreatedView!.FetchXml.Should().Contain("cts_delay");
        _gateway.CreatedView.LayoutXml.Should().Contain("object=\"10021\"", "the layout is server-built (I3)");
        _gateway.Adds.Should().ContainSingle(a => a.Type == 26 && a.Id == _gateway.ViewId);
        _gateway.Published.Should().ContainSingle().Which.Should().Be("cts_invoice");
        result.Operation.Should().Be("create_view");
        _journal.Entries.Should().ContainSingle(e => e.ToolName == "create_view");
        _usage.Count.Should().Be(1);
    }

    [Fact]
    public async Task Create_view_with_invalid_custom_fetchxml_is_refused_before_any_write()
    {
        var run = ArrangeRunWithFix();

        var act = () => CreateService().CreateViewAsync(run.Id,
            new CreateViewInput("cts_invoice", "Bad view", ["cts_name"],
                FetchXml: "<fetch><entity name='cts_invoice'><attribute name='cts_ghost'/></entity></fetch>"));

        (await act.Should().ThrowAsync<FetchXmlValidationException>()).WithMessage("*cts_ghost*");
        _gateway.CreatedView.Should().BeNull();
        _gateway.Published.Should().BeEmpty();
    }

    [Fact]
    public async Task Update_view_validates_fetch_rebuilds_layout_and_joins_the_fix()
    {
        var run = ArrangeRunWithFix();
        const string fetchXml = "<fetch><entity name=\"cts_invoice\"><attribute name=\"cts_name\"/><attribute name=\"cts_delay\"/></entity></fetch>";

        var result = await CreateService().UpdateViewFetchXmlAsync(run.Id,
            new UpdateViewFetchXmlInput(_gateway.ViewId, fetchXml));

        _gateway.UpdatedView!.Value.FetchXml.Should().Be(fetchXml);
        _gateway.UpdatedView.Value.LayoutXml.Should().Contain("cts_delay", "layout derives from the fetch attributes");
        _gateway.Adds.Should().ContainSingle(a => a.Type == 26);
        result.TableLogicalName.Should().Be("cts_invoice");
    }

    [Fact]
    public async Task Managed_view_update_is_refused()
    {
        var run = ArrangeRunWithFix();
        _gateway.ViewIsManaged = true;

        var act = () => CreateService().UpdateViewFetchXmlAsync(run.Id,
            new UpdateViewFetchXmlInput(_gateway.ViewId, "<fetch><entity name=\"cts_invoice\"><attribute name=\"cts_name\"/></entity></fetch>"));

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("*managed*");
        _gateway.UpdatedView.Should().BeNull();
    }

    [Fact]
    public async Task Run_without_fix_is_refused()
    {
        _runs.Run = new Run { WorkItemId = "WI-1002" };

        var act = () => CreateService().CreateViewAsync(_runs.Run.Id,
            new CreateViewInput("cts_invoice", "View", ["cts_name"]));

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("create_fix_solution first");
    }
}
