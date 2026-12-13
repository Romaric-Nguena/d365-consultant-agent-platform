using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// F-502: the coded rules of step registration — filtering attributes required on Update
/// (proposition #11, Learn-verified), columns checked against the metadata, stage/mode
/// validated, and the step joins the run's FIX.
/// </summary>
public class PluginRegistrationServiceTests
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
        public DataversePluginStepSpec? Registered { get; private set; }

        public List<(int Type, Guid Id)> Adds { get; } = [];

        public Guid StepId { get; } = Guid.NewGuid();

        public override Task<DataverseTableInfo> GetTableInfoAsync(string table, CancellationToken ct = default) =>
            Task.FromResult(new DataverseTableInfo(table, 10042, $"{table}id", ["cts_name", "cts_delayint", "statuscode"]));

        public override Task<Guid> RegisterPluginStepAsync(DataversePluginStepSpec spec, CancellationToken ct = default)
        {
            Registered = spec;
            return Task.FromResult(StepId);
        }

        public override Task AddSolutionComponentAsync(string s, int type, Guid id, bool a, bool d, CancellationToken ct = default)
        {
            Adds.Add((type, id));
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
            Task.FromResult<IReadOnlyList<ActionLogEntry>>(Entries);

        public Task<string?> LastWriteToolSinceAsync(DateTime d, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);
    }

    private sealed class FakeUsage : IUsageRecorder
    {
        public List<string?> Metadata { get; } = [];

        public Task RecordAsync(UsageKind k, decimal q, string u, Guid? r = null, string? w = null, string? m = null, CancellationToken ct = default)
        {
            Metadata.Add(m);
            return Task.CompletedTask;
        }
    }

    private readonly FakeRuns _runs = new();
    private readonly FakeGateway _gateway = new();
    private readonly FakeJournal _journal = new();
    private readonly FakeUsage _usage = new();

    private PluginRegistrationService CreateService() => new(_runs, _gateway, _journal, _usage);

    private Run ArrangeRun()
    {
        var run = new Run { WorkItemId = "WI-502", FixSolutionUniqueName = "FIX_CTS_WI502_plugin" };
        _runs.Run = run;
        return run;
    }

    [Fact]
    public async Task Update_step_without_filtering_attributes_is_refused()
    {
        var run = ArrangeRun();

        var act = () => CreateService().RegisterStepAsync(run.Id,
            new RegisterStepInput("Acme.Plugins.AccountPreUpdate", "Update", "account"));

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("filtering attributes").And.Contain("every column change");
        _gateway.Registered.Should().BeNull("nothing must be registered on refusal");
        _journal.Entries.Should().ContainSingle(e => e.Outcome == ActionOutcome.Refused);
        _usage.Metadata.Should().ContainSingle().Which.Should().Contain("refused");
    }

    [Fact]
    public async Task Create_step_needs_no_filtering_attributes()
    {
        var run = ArrangeRun();

        var result = await CreateService().RegisterStepAsync(run.Id,
            new RegisterStepInput("Acme.Plugins.AccountPostCreate", "Create", "account"));

        result.FilteringAttributes.Should().BeEmpty();
        _gateway.Registered!.Message.Should().Be("Create");
        _gateway.Registered.Stage.Should().Be(40, "PostOperation");
        _gateway.Registered.Mode.Should().Be(0, "Synchronous");
    }

    [Fact]
    public async Task Filtering_attributes_must_exist_on_the_table()
    {
        var run = ArrangeRun();

        var act = () => CreateService().RegisterStepAsync(run.Id,
            new RegisterStepInput("Acme.Plugins.X", "Update", "cts_invoice", FilteringAttributes: ["cts_delayint", "cts_ghost"]));

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("cts_ghost").And.Contain("do not exist");
        _gateway.Registered.Should().BeNull();
    }

    [Fact]
    public async Task Nominal_registration_normalizes_and_joins_the_fix()
    {
        var run = ArrangeRun();

        var result = await CreateService().RegisterStepAsync(run.Id, new RegisterStepInput(
            "Acme.Plugins.InvoicePreUpdate", "Update", "CTS_Invoice", "PreOperation", "Asynchronous",
            ["CTS_DelayInt", "cts_delayint"]));

        result.FilteringAttributes.Should().ContainSingle("duplicates and case are normalized")
            .Which.Should().Be("cts_delayint");
        result.TableLogicalName.Should().Be("cts_invoice");
        result.StepName.Should().Be("Acme.Plugins.InvoicePreUpdate: Update of cts_invoice");
        _gateway.Registered!.Stage.Should().Be(20, "PreOperation");
        _gateway.Registered.Mode.Should().Be(1, "Asynchronous");
        _gateway.Adds.Should().ContainSingle(a => a.Type == 92 && a.Id == _gateway.StepId,
            "the step joins the run's FIX");
        _journal.Entries.Should().ContainSingle(e => e.ToolName == "register_step" && e.Outcome == ActionOutcome.Success);
    }

    [Theory]
    [InlineData("Whenever", "Synchronous", "stage")]
    [InlineData("PostOperation", "Eventually", "mode")]
    public async Task Unknown_stage_or_mode_is_refused(string stage, string mode, string expected)
    {
        var run = ArrangeRun();

        var act = () => CreateService().RegisterStepAsync(run.Id,
            new RegisterStepInput("Acme.Plugins.X", "Create", "account", stage, mode));

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.ToLowerInvariant().Should().Contain(expected);
    }

    [Fact]
    public async Task A_run_without_fix_cannot_register_a_step()
    {
        _runs.Run = new Run { WorkItemId = "WI-502" };

        var act = () => CreateService().RegisterStepAsync(_runs.Run.Id,
            new RegisterStepInput("Acme.Plugins.X", "Create", "account"));

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("create_fix_solution");
    }
}
