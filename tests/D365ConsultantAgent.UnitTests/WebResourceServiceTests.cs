using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class WebResourceServiceTests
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

    private sealed class FakeProfiles : IClientProfileRepository
    {
        public ClientProfile? Profile { get; set; }

        public Task<ClientProfile?> GetAsync(CancellationToken ct = default) => Task.FromResult(Profile);

        public Task<ClientProfile> UpsertAsync(ClientProfile p, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeGateway : DataverseGatewayStubBase
    {
        public Dictionary<string, DataverseWebResourceInfo> Existing { get; } = [];

        public DataverseWebResourceSpec? Upserted { get; private set; }

        public Guid? Published { get; private set; }

        public List<(int Type, Guid Id)> Adds { get; } = [];

        public Guid NewId { get; } = Guid.NewGuid();

        public override Task<DataversePublisher> GetSolutionPublisherAsync(string solutionUniqueName, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DataversePublisher(Guid.NewGuid(), "acmepub", "Acme", "cts", false));

        public override Task<DataverseWebResourceInfo?> GetWebResourceAsync(string name, bool includeContent = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(Existing.GetValueOrDefault(name));

        public override Task<DataverseWebResourceUpsert> UpsertWebResourceAsync(DataverseWebResourceSpec spec, CancellationToken cancellationToken = default)
        {
            Upserted = spec;
            var existing = Existing.GetValueOrDefault(spec.Name);
            return Task.FromResult(new DataverseWebResourceUpsert(existing?.Id ?? NewId, existing is null));
        }

        public override Task PublishWebResourceAsync(Guid webResourceId, CancellationToken cancellationToken = default)
        {
            Published = webResourceId;
            return Task.CompletedTask;
        }

        public override Task AddSolutionComponentAsync(string s, int componentType, Guid componentId, bool a, bool d, CancellationToken cancellationToken = default)
        {
            Adds.Add((componentType, componentId));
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
        public List<string?> Metadata { get; } = [];

        public Task RecordAsync(UsageKind k, decimal q, string u, Guid? r = null, string? w = null, string? m = null, CancellationToken ct = default)
        {
            Metadata.Add(m);
            return Task.CompletedTask;
        }
    }

    private readonly FakeRuns _runs = new();
    private readonly FakeProfiles _profiles = new();
    private readonly FakeGateway _gateway = new();
    private readonly FakeJournal _journal = new();
    private readonly FakeUsage _usage = new();

    private WebResourceService CreateService() => new(_runs, _profiles, _gateway, _journal, _usage);

    private Run ArrangeRunWithFix()
    {
        var run = new Run { WorkItemId = "WI-1001", FixSolutionUniqueName = "FIX_CTS_WI1001_delai_relance" };
        _runs.Run = run;
        return run;
    }

    [Fact]
    public async Task Upsert_creates_when_absent_and_joins_the_fix()
    {
        var run = ArrangeRunWithFix();

        var result = await CreateService().UpsertAsync(run.Id,
            new UpsertWebResourceInput("cts_/js/invoice_form.js", "console.log('hi');"));

        result.Created.Should().BeTrue();
        _gateway.Upserted!.JavaScript.Should().Contain("console.log");
        _gateway.Adds.Should().ContainSingle(a => a.Type == 61 && a.Id == _gateway.NewId);
        _journal.Entries.Should().ContainSingle(e => e.ToolName == "upsert_webresource" && e.Outcome == ActionOutcome.Success);
    }

    [Fact]
    public async Task Upsert_updates_when_present()
    {
        var run = ArrangeRunWithFix();
        var existingId = Guid.NewGuid();
        _gateway.Existing["cts_/js/invoice_form.js"] = new DataverseWebResourceInfo(existingId, "cts_/js/invoice_form.js", false);

        var result = await CreateService().UpsertAsync(run.Id,
            new UpsertWebResourceInput("cts_/js/invoice_form.js", "v2();"));

        result.Created.Should().BeFalse();
        result.WebResourceId.Should().Be(existingId);
    }

    [Fact]
    public async Task Non_conforming_name_is_a_blocking_warning_journaled_and_billed()
    {
        var run = ArrangeRunWithFix();

        // Fallback convention: publisher prefix of the FIX.
        var act = () => CreateService().UpsertAsync(run.Id,
            new UpsertWebResourceInput("rogue_/js/hack.js", "x();"));

        (await act.Should().ThrowAsync<NamingConventionViolationException>())
            .Which.Message.Should().Contain("cts_");
        _gateway.Upserted.Should().BeNull("nothing must be written on refusal");
        _journal.Entries.Should().ContainSingle(e => e.Outcome == ActionOutcome.Refused);
        _usage.Metadata.Should().ContainSingle().Which.Should().Contain("refused");
    }

    [Theory]
    [InlineData("var t = window.top;", "window.top")]
    [InlineData("document.getElementById('name').hide();", "document.")]
    [InlineData("el.querySelector('.btn').remove();", "querySelector")]
    [InlineData("var v = Xrm.Page.getAttribute('name');", "Xrm.Page")]
    [InlineData("alert('saved');", "alert(")]
    public async Task Unsupported_js_pattern_is_refused_with_rule_and_line(string dirtyLine, string expectedRule)
    {
        var run = ArrangeRunWithFix();
        var script = $"function onLoad(ctx) {{\n    {dirtyLine}\n}}";

        var act = () => CreateService().UpsertAsync(run.Id,
            new UpsertWebResourceInput("cts_/js/invoice_form.js", script));

        var thrown = (await act.Should().ThrowAsync<WebResourceLintException>()).Which;
        thrown.Message.Should().Contain(expectedRule).And.Contain("line 2", "the refusal names the offending line");
        _gateway.Upserted.Should().BeNull("nothing must be written on refusal");
        _journal.Entries.Should().ContainSingle(e => e.Outcome == ActionOutcome.Refused);
        _usage.Metadata.Should().ContainSingle().Which.Should().Contain("refused");
    }

    [Fact]
    public async Task Clean_supported_script_passes_the_lint()
    {
        var run = ArrangeRunWithFix();
        const string clean = """
            function onLoad(executionContext) {
                var formContext = executionContext.getFormContext();
                formContext.getAttribute("cts_name").setValue("ok");
                Xrm.Navigation.openAlertDialog({ text: "saved" });
            }
            """;

        var result = await CreateService().UpsertAsync(run.Id,
            new UpsertWebResourceInput("cts_/js/invoice_form.js", clean));

        result.Created.Should().BeTrue("openAlertDialog and formContext are the supported patterns");
    }

    [Fact]
    public async Task Lint_reports_every_violation_at_once()
    {
        var run = ArrangeRunWithFix();
        const string dirty = """
            function onLoad() {
                var v = Xrm.Page.getAttribute("name");
                window.top.location.reload();
            }
            """;

        var act = () => CreateService().UpsertAsync(run.Id,
            new UpsertWebResourceInput("cts_/js/invoice_form.js", dirty));

        (await act.Should().ThrowAsync<WebResourceLintException>())
            .Which.Violations.Should().HaveCount(2, "one pass reports everything to fix");
    }

    [Fact]
    public async Task Client_profile_convention_takes_precedence_over_the_prefix_fallback()
    {
        var run = ArrangeRunWithFix();
        _profiles.Profile = new ClientProfile
        {
            Name = "ACME",
            NamingConventionsJson = """{"webResourceNameRegex":"^cts_/js/[a-z_]+\\.js$"}""",
        };

        // Matches the prefix but not the profile convention → refused.
        var bad = () => CreateService().UpsertAsync(run.Id,
            new UpsertWebResourceInput("cts_random.js", "x();"));
        (await bad.Should().ThrowAsync<NamingConventionViolationException>())
            .Which.Message.Should().Contain("naming convention");

        var ok = await CreateService().UpsertAsync(run.Id,
            new UpsertWebResourceInput("cts_/js/invoice_form.js", "x();"));
        ok.Created.Should().BeTrue();
    }

    [Fact]
    public async Task Publish_targets_an_existing_web_resource()
    {
        var run = ArrangeRunWithFix();
        var existingId = Guid.NewGuid();
        _gateway.Existing["cts_/js/invoice_form.js"] = new DataverseWebResourceInfo(existingId, "cts_/js/invoice_form.js", false);

        var result = await CreateService().PublishAsync(run.Id, "cts_/js/invoice_form.js");

        _gateway.Published.Should().Be(existingId);
        result.Operation.Should().Be("publish_webresource");

        var missing = () => CreateService().PublishAsync(run.Id, "cts_/js/ghost.js");
        (await missing.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("upsert it first");
    }

    /// <summary>
    /// Proposition #50b. La lecture n'exige <b>ni run ni plan</b> : elle ne change rien, et la
    /// verrouiller rendrait impossible le diagnostic qu'elle sert — c'est precisement ce qui a
    /// oblige a reecrire a l'aveugle en T4b.
    /// </summary>
    [Fact]
    public async Task Reading_needs_no_run_and_returns_the_content_with_the_managed_state()
    {
        const string source = "Contoso.ExpenseReport = {};";
        var id = Guid.NewGuid();
        _gateway.Existing["cts_/js/invoice_form.js"] =
            new DataverseWebResourceInfo(id, "cts_/js/invoice_form.js", IsManaged: true, JavaScript: source);

        var lu = await CreateService().ReadAsync("cts_/js/invoice_form.js");

        lu.Should().NotBeNull();
        lu!.WebResourceId.Should().Be(id);
        lu.JavaScript.Should().Be(source);
        lu.Length.Should().Be(source.Length);
        lu.Managed.Should().BeTrue("le savoir d'avance evite un upsert refuse plus tard");
    }

    [Fact]
    public async Task Reading_an_unknown_name_yields_null_so_the_caller_can_say_so()
    {
        (await CreateService().ReadAsync("cts_/js/ghost.js")).Should().BeNull();
    }
}
