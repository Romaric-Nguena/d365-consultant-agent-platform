using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;
using FluentAssertions;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-104 acceptance criteria on the real Dev environment: view created then modified via the
/// tools, published (visible in the app), present in the FIX; invalid FetchXML refused with an
/// actionable message before any write.
/// </summary>
[Trait("Category", "RequiresDataverse")]
public class RealViewToolsTests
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
    public async Task View_created_updated_published_and_in_the_fix()
    {
        var options = DataverseTestConfiguration.Load();
        using var client = new ServiceClient(DataverseConnectionStringBuilder.Build(options));
        client.IsReady.Should().BeTrue(client.LastError);
        using var gateway = new ServiceClientDataverseGateway(options);

        var suffix = Random.Shared.Next(1000, 9999).ToString();
        var table = $"fft_view{suffix}";
        string? fix = null;

        try
        {
            // Arrange: FIX + table + one extra column, through the existing tools.
            var run = new Run { WorkItemId = $"WI{suffix}" };
            var publisher = (await gateway.ListPublishersAsync()).First(p => p.UniqueName == "d365agenttest");
            fix = $"FIX_FFT_WI{suffix}_view_e2e";
            await gateway.CreateSolutionAsync(new DataverseSolutionSpec(fix, fix, publisher.Id, "F-104 E2E", "1.0.0"));
            run.FixSolutionUniqueName = fix;

            var schema = new SchemaService(new FakeRuns { Run = run }, gateway, new NoopJournal(), new NoopUsage(), new NullProfileRepository());
            await schema.CreateTableAsync(run.Id, new CreateTableInput(table, $"FF View {suffix}"));
            await schema.CreateColumnAsync(run.Id, new CreateColumnInput(table, $"fft_delayint", "Delay", "integer"));

            var views = new ViewService(new FakeRuns { Run = run }, gateway, new NoopJournal(), new NoopUsage());

            // Create: server-built query and layout, published.
            var created = await views.CreateViewAsync(run.Id,
                new CreateViewInput(table, $"FF Overdue {suffix}", ["fft_name", $"fft_delayint"]));

            var stored = client.Retrieve("savedquery", created.ViewId, new ColumnSet("name", "fetchxml", "layoutxml"));
            stored.GetAttributeValue<string>("fetchxml").Should().Contain($"fft_delayint");
            stored.GetAttributeValue<string>("layoutxml").Should().Contain($"fft_delayint");

            // Update: new fetch with a filter, validated then applied.
            var newFetch = $"""
                <fetch><entity name="{table}"><attribute name="fft_name"/><attribute name="fft_delayint"/>
                <filter><condition attribute="fft_delayint" operator="gt" value="30"/></filter>
                </entity></fetch>
                """;
            await views.UpdateViewFetchXmlAsync(run.Id, new UpdateViewFetchXmlInput(created.ViewId, newFetch));

            var updated = client.Retrieve("savedquery", created.ViewId, new ColumnSet("fetchxml"));
            updated.GetAttributeValue<string>("fetchxml").Should().Contain("operator=\"gt\"");

            // The view is in the FIX.
            var components = await gateway.GetSolutionComponentsAsync(fix);
            components.Should().Contain(c => c.ComponentType == 26 && c.ObjectId == created.ViewId);

            // Invalid FetchXML → actionable refusal, nothing written.
            var refused = () => views.UpdateViewFetchXmlAsync(run.Id, new UpdateViewFetchXmlInput(
                created.ViewId,
                $"<fetch><entity name=\"{table}\"><attribute name=\"fft_ghost\"/></entity></fetch>"));
            (await refused.Should().ThrowAsync<FetchXmlValidationException>())
                .Which.Message.Should().Contain("fft_ghost");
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
