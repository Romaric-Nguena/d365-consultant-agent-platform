using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;
using FluentAssertions;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-103b acceptance criteria on the real Dev environment: column label updated + option added,
/// modified components in the FIX, metadata read back confirms the changes; managed and missing
/// components are refused cleanly.
/// </summary>
[Trait("Category", "RequiresDataverse")]
public class RealSchemaUpdateTests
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
    public async Task Updates_land_in_metadata_and_in_the_fix_managed_is_refused()
    {
        var options = DataverseTestConfiguration.Load();
        using var client = new ServiceClient(DataverseConnectionStringBuilder.Build(options));
        client.IsReady.Should().BeTrue(client.LastError);
        using var gateway = new ServiceClientDataverseGateway(options);

        var suffix = Random.Shared.Next(1000, 9999).ToString();
        var table = $"fft_upd{suffix}";
        var column = $"fft_delay{suffix}";
        var optionSet = $"fft_upstatus{suffix}";
        string? fix = null;

        try
        {
            // Arrange: FIX + table + column + option set through the create tools.
            var run = new Run { WorkItemId = $"WI{suffix}" };
            var publisher = (await gateway.ListPublishersAsync()).First(p => p.UniqueName == "d365agenttest");
            fix = $"FIX_FFT_WI{suffix}_upd_e2e";
            await gateway.CreateSolutionAsync(new DataverseSolutionSpec(fix, fix, publisher.Id, "F-103b E2E", "1.0.0"));
            run.FixSolutionUniqueName = fix;
            var schema = new SchemaService(new FakeRuns { Run = run }, gateway, new NoopJournal(), new NoopUsage(), new NullProfileRepository());

            await schema.CreateTableAsync(run.Id, new CreateTableInput(table, $"FF Upd {suffix}"));
            var created = await schema.CreateColumnAsync(run.Id, new CreateColumnInput(table, column, "Delay", "text"));
            await schema.CreateOptionSetAsync(run.Id, new CreateOptionSetInput(optionSet, "FF UpStatus", ["Open"]));

            // Act: update column label + description, add an option.
            var columnUpdate = await schema.UpdateColumnAsync(run.Id,
                new UpdateColumnInput(table, column, DisplayName: "Delay (days)", Description: "Days before reminder"));
            var optionSetUpdate = await schema.UpdateOptionSetAsync(run.Id,
                new UpdateOptionSetInput(optionSet, AddOptions: ["Closed"]));
            await schema.UpdateTableAsync(run.Id, new UpdateTableInput(table, Description: "Updated by F-103b"));

            // Assert: metadata read back confirms the changes.
            var attribute = (RetrieveAttributeResponse)client.Execute(new RetrieveAttributeRequest
            {
                EntityLogicalName = table,
                LogicalName = column,
                RetrieveAsIfPublished = true,
            });
            attribute.AttributeMetadata.DisplayName.UserLocalizedLabel!.Label.Should().Be("Delay (days)");
            attribute.AttributeMetadata.Description!.UserLocalizedLabel!.Label.Should().Be("Days before reminder");

            var retrievedOptionSet = (RetrieveOptionSetResponse)client.Execute(new RetrieveOptionSetRequest { Name = optionSet });
            ((OptionSetMetadata)retrievedOptionSet.OptionSetMetadata).Options
                .Select(o => o.Label.UserLocalizedLabel!.Label)
                .Should().Contain(["Open", "Closed"]);

            // Modified components are in the FIX.
            var components = await gateway.GetSolutionComponentsAsync(fix);
            components.Should().Contain(c => c.ComponentType == 2 && c.ObjectId == columnUpdate.MetadataId);
            components.Should().Contain(c => c.ComponentType == 9 && c.ObjectId == optionSetUpdate.MetadataId);

            // Managed component → clean refusal; missing component → clean error.
            var managed = () => schema.UpdateColumnAsync(run.Id,
                new UpdateColumnInput("account", "name", DisplayName: "Hacked"));
            (await managed.Should().ThrowAsync<DataverseGatewayException>())
                .Which.Message.Should().Contain("managed");

            var missing = () => schema.UpdateColumnAsync(run.Id,
                new UpdateColumnInput(table, "fft_ghost", DisplayName: "Ghost"));
            await missing.Should().ThrowAsync<DataverseGatewayException>();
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

            try
            {
                client.Execute(new DeleteOptionSetRequest { Name = optionSet });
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
