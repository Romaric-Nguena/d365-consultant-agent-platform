using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;
using FluentAssertions;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-103 acceptance criterion 1 on the real Dev environment: end-to-end table + column +
/// relationship (+ option set) created through SchemaService, all present in the FIX with a
/// compliant prefix. Cleans up everything afterwards.
/// </summary>
[Trait("Category", "RequiresDataverse")]
public class RealSchemaToolsTests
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
    public async Task End_to_end_schema_scenario_lands_in_the_fix_with_compliant_prefixes()
    {
        var options = DataverseTestConfiguration.Load();
        using var client = new ServiceClient(DataverseConnectionStringBuilder.Build(options));
        client.IsReady.Should().BeTrue(client.LastError);
        using var gateway = new ServiceClientDataverseGateway(options);

        var suffix = Random.Shared.Next(1000, 9999).ToString();
        var table = $"fft_sch{suffix}";
        var optionSet = $"fft_status{suffix}";
        string? fix = null;

        try
        {
            // FIX container for the run.
            var run = new Run { WorkItemId = $"WI{suffix}" };
            var publisher = (await gateway.ListPublishersAsync()).First(p => p.UniqueName == "d365agenttest");
            fix = $"FIX_FFT_WI{suffix}_schema_e2e";
            await gateway.CreateSolutionAsync(new DataverseSolutionSpec(fix, fix, publisher.Id, "F-103 E2E", "1.0.0"));
            run.FixSolutionUniqueName = fix;

            var schema = new SchemaService(new FakeRuns { Run = run }, gateway, new NoopJournal(), new NoopUsage(), new NullProfileRepository());

            // Table + columns + option set + relationship, all through the schema tools.
            // Ownership explicitly set to organization to exercise the choice end to end.
            var tableResult = await schema.CreateTableAsync(run.Id,
                new CreateTableInput(table, $"FF Sch {suffix}", Ownership: "organization"));

            var entityMetadata = ((RetrieveEntityResponse)client.Execute(new RetrieveEntityRequest
            {
                LogicalName = table,
                EntityFilters = EntityFilters.Entity,
            })).EntityMetadata;
            entityMetadata.OwnershipType.Should().Be(OwnershipTypes.OrganizationOwned,
                "the requested record ownership must be honoured");
            var columnResult = await schema.CreateColumnAsync(run.Id,
                new CreateColumnInput(table, $"fft_delayint", "Delay (days)", "integer"));
            var optionSetResult = await schema.CreateOptionSetAsync(run.Id,
                new CreateOptionSetInput(optionSet, "FF Status", ["Open", "Closed"]));
            var choiceResult = await schema.CreateColumnAsync(run.Id,
                new CreateColumnInput(table, $"fft_statecode", "State", "choice", GlobalOptionSetName: optionSet));
            // F-204b: schemaName omitted → the server generates the documented motif.
            var relationshipResult = await schema.CreateRelationshipAsync(run.Id,
                new CreateRelationshipInput(null, "account", table, "fft_accountid", "Account"));
            relationshipResult.SchemaName.Should().Be($"fft_account_1toN_sch{suffix}_accountid",
                "the relationship name follows [prefix]_[parent]_1toN_[child]_[key]");

            // Criterion 1: everything is present in the FIX. A table CREATED by the run joins
            // complete (behavior 0) — segmented, the platform reports a dependency on the
            // Active layer and the FIX would not import (F-204). Its subcomponents (columns,
            // relationship) are absorbed under the root; the global option set stays explicit.
            columnResult.MetadataId.Should().NotBeEmpty();
            choiceResult.MetadataId.Should().NotBeEmpty();
            relationshipResult.MetadataId.Should().NotBeEmpty();
            var components = await gateway.GetSolutionComponentsAsync(fix);
            components.Should().Contain(c => c.ComponentType == 1 && c.ObjectId == tableResult.MetadataId)
                .Which.RootComponentBehavior.Should().Be(0,
                    "a new table joins the FIX complete; I4 segmentation applies to existing tables");
            components.Should().Contain(c => c.ComponentType == 9 && c.ObjectId == optionSetResult.MetadataId);

            // Prefix compliance proven by creation success under the fft publisher; a
            // non-compliant name is refused before touching Dataverse.
            var refused = () => schema.CreateColumnAsync(run.Id,
                new CreateColumnInput(table, "new_rogue", "Rogue", "text"));
            await refused.Should().ThrowAsync<PrefixViolationException>();

            // F-204b: type-naming convention refused before touching Dataverse.
            var badName = () => schema.CreateColumnAsync(run.Id,
                new CreateColumnInput(table, "fft_rogue", "Rogue", "integer"));
            (await badName.Should().ThrowAsync<NamingViolationException>())
                .Which.Message.Should().Contain("int", "the refusal names the expected motif");
        }
        finally
        {
            TryDelete(client, "solution", "uniquename", fix);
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

    private static void TryDelete(ServiceClient client, string entity, string keyAttribute, string? keyValue)
    {
        if (keyValue is null)
        {
            return;
        }

        try
        {
            var query = new QueryExpression(entity)
            {
                ColumnSet = new ColumnSet($"{entity}id"),
                Criteria = { Conditions = { new ConditionExpression(keyAttribute, ConditionOperator.Equal, keyValue) } },
            };
            var record = client.RetrieveMultiple(query).Entities.FirstOrDefault();
            if (record is not null)
            {
                client.Delete(entity, record.Id);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }
}
