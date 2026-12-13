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
/// F-107 acceptance criterion on the real environment: a FIX holding a JS web resource with
/// known violations → blocking verdict; a clean FIX → pass; reports archived as artifacts.
/// Runs the real Solution Checker via the Power Apps Checker API (several minutes per run).
/// </summary>
[Trait("Category", "RequiresDataverse")]
public class RealSolutionCheckerTests
{
    private const string BadJavaScript = """
        function onLoad() {
            eval("var x = 1");
            var req = new XMLHttpRequest();
            req.open("GET", "/api/data", false);
            req.send();
            var name = Xrm.Page.getAttribute("name").getValue();
            window.showModalDialog("dialog.html");
        }
        """;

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
        public string TenantSchema => "real_check";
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
    public async Task Known_violation_blocks_and_clean_solution_passes()
    {
        var options = DataverseTestConfiguration.Load();
        using var client = new ServiceClient(DataverseConnectionStringBuilder.Build(options));
        client.IsReady.Should().BeTrue(client.LastError);
        using var gateway = new ServiceClientDataverseGateway(options);

        var suffix = Random.Shared.Next(1000, 9999).ToString();
        var artifactsRoot = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N"));
        var artifacts = new FileSystemArtifactStore(artifactsRoot, new FakeTenant());
        var publisher = (await gateway.ListPublishersAsync()).First(p => p.UniqueName == "d365agenttest");

        string? dirtyFix = $"FIX_FFT_WI{suffix}D_check";
        string? cleanFix = $"FIX_FFT_WI{suffix}C_check";
        Guid? webResourceId = null;
        var cleanTable = $"fft_chk{suffix}";

        try
        {
            // Dirty FIX: a JS web resource with known checker violations (sync XHR, eval, Xrm.Page...).
            var dirtyRun = new Run { WorkItemId = $"WI{suffix}D", FixSolutionUniqueName = dirtyFix };
            await gateway.CreateSolutionAsync(new DataverseSolutionSpec(dirtyFix, dirtyFix, publisher.Id, "F-107 dirty", "1.0.0"));
            // Raw gateway on purpose: the F-204c lint would rightly refuse this fixture via
            // upsert_webresource — the CHECKER gate is what this test proves.
            var upserted = await gateway.UpsertWebResourceAsync(
                new DataverseWebResourceSpec($"fft_/js/bad_{suffix}.js", null, null, BadJavaScript));
            webResourceId = upserted.Id;
            await gateway.AddSolutionComponentAsync(dirtyFix, 61, upserted.Id, false, false);

            var checker = new CheckerApiSolutionChecker(
                new FakeRuns { Run = dirtyRun }, gateway, artifacts, new NoopJournal(), new NoopUsage(),
                options, new CheckerOptions());

            var dirtyResult = await checker.RunCheckAsync(dirtyRun.Id);

            dirtyResult.Blocking.Should().BeTrue(
                $"the fixture JS carries known critical/high violations (found: {string.Join(", ", dirtyResult.IssueCountsBySeverity)})");
            dirtyResult.Verdict.Should().Be(SolutionCheckResult.VerdictBlocked);
            (await artifacts.ExistsAsync(dirtyResult.ReportArtifactRef)).Should().BeTrue("the report must be archived");

            // Clean FIX: a bare custom table.
            var cleanRun = new Run { WorkItemId = $"WI{suffix}C", FixSolutionUniqueName = cleanFix };
            await gateway.CreateSolutionAsync(new DataverseSolutionSpec(cleanFix, cleanFix, publisher.Id, "F-107 clean", "1.0.0"));
            var schema = new SchemaService(new FakeRuns { Run = cleanRun }, gateway, new NoopJournal(), new NoopUsage(), new NullProfileRepository());
            await schema.CreateTableAsync(cleanRun.Id, new CreateTableInput(cleanTable, $"FF Chk {suffix}"));

            var cleanChecker = new CheckerApiSolutionChecker(
                new FakeRuns { Run = cleanRun }, gateway, artifacts, new NoopJournal(), new NoopUsage(),
                options, new CheckerOptions());

            var cleanResult = await cleanChecker.RunCheckAsync(cleanRun.Id);

            cleanResult.Blocking.Should().BeFalse(
                $"a bare table must not carry critical/high issues (found: {string.Join(", ", cleanResult.IssueCountsBySeverity)})");
            cleanResult.Verdict.Should().Be(SolutionCheckResult.VerdictPass);
            (await artifacts.ExistsAsync(cleanResult.ReportArtifactRef)).Should().BeTrue();
        }
        finally
        {
            TryDeleteSolution(client, dirtyFix);
            TryDeleteSolution(client, cleanFix);
            if (webResourceId is not null)
            {
                try
                {
                    client.Delete("webresource", webResourceId.Value);
                }
                catch
                {
                    // Best-effort cleanup.
                }
            }

            try
            {
                client.Execute(new DeleteEntityRequest { LogicalName = cleanTable });
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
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
