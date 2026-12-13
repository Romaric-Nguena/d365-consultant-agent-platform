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
/// F-102 acceptance criteria on the real Dev environment:
/// 1. adding a column does NOT embark the whole table (solution inspection);
/// 2. a missing dependency is detected and reported before any export.
/// Creates a disposable custom table; cleans everything up afterwards.
/// </summary>
[Trait("Category", "RequiresDataverse")]
public class RealSegmentedComponentTests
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
    public async Task Segmented_column_add_and_missing_dependency_detection()
    {
        var options = DataverseTestConfiguration.Load();
        using var client = new ServiceClient(DataverseConnectionStringBuilder.Build(options));
        client.IsReady.Should().BeTrue(client.LastError);
        using var gateway = new ServiceClientDataverseGateway(options);

        EnsureTestPublisher(client);

        var suffix = Random.Shared.Next(1000, 9999).ToString();
        var entitySchema = $"fft_seg{suffix}";
        var entityLogical = entitySchema.ToLowerInvariant();
        string? fixA = null;
        string? fixB = null;

        try
        {
            // Arrange: disposable custom table + extra column (via raw SDK — schema tools arrive with F-103).
            var entityResponse = (CreateEntityResponse)client.Execute(new CreateEntityRequest
            {
                Entity = new EntityMetadata
                {
                    SchemaName = entitySchema,
                    DisplayName = new Label($"FF Seg {suffix}", 1033),
                    DisplayCollectionName = new Label($"FF Segs {suffix}", 1033),
                    OwnershipType = OwnershipTypes.UserOwned,
                },
                PrimaryAttribute = new StringAttributeMetadata
                {
                    SchemaName = $"{entitySchema}_name",
                    MaxLength = 100,
                    DisplayName = new Label("Name", 1033),
                },
            });
            var columnResponse = (CreateAttributeResponse)client.Execute(new CreateAttributeRequest
            {
                EntityName = entityLogical,
                Attribute = new StringAttributeMetadata
                {
                    SchemaName = $"{entitySchema}_extra",
                    MaxLength = 100,
                    DisplayName = new Label("Extra", 1033),
                },
            });

            // FIX A: add ONLY the new column, segmented.
            var runA = new Run { WorkItemId = $"WI{suffix}1" };
            var componentService = new FixComponentService(new FakeRuns { Run = runA }, gateway, new NoopJournal(), new NoopUsage());
            runA.FixSolutionUniqueName = fixA = await CreateFixAsync(gateway, runA, "seg_column");

            await componentService.AddComponentAsync(runA.Id, "column", columnResponse.AttributeId);

            // Criterion 1: the table is present as a SHELL (behavior != 0), never the full table.
            var components = await gateway.GetSolutionComponentsAsync(fixA);
            components.Should().Contain(c => c.ComponentType == 2 && c.ObjectId == columnResponse.AttributeId,
                "the column itself must be in the FIX");
            var entityRow = components.Should().Contain(c => c.ComponentType == 1 && c.ObjectId == entityResponse.EntityId).Subject;
            entityRow.RootComponentBehavior.Should().NotBe(0,
                "adding a column must never embark the whole table (invariant I4)");

            // Criterion 2: FIX B contains only a view of the table → the table dependency is missing.
            var viewId = FindAnyViewId(client, entityLogical);
            var runB = new Run { WorkItemId = $"WI{suffix}2" };
            var componentServiceB = new FixComponentService(new FakeRuns { Run = runB }, gateway, new NoopJournal(), new NoopUsage());
            runB.FixSolutionUniqueName = fixB = await CreateFixAsync(gateway, runB, "seg_missing");

            await componentServiceB.AddComponentAsync(runB.Id, "view", viewId);

            var report = await componentServiceB.CheckMissingDependenciesAsync(runB.Id);
            report.ExportReady.Should().BeFalse("the view's table is not in the FIX");
            report.Missing.Should().Contain(m => m.RequiredComponentType == "table",
                "the missing table dependency must be reported before export");
        }
        finally
        {
            TryDeleteSolution(client, fixA);
            TryDeleteSolution(client, fixB);
            try
            {
                client.Execute(new DeleteEntityRequest { LogicalName = entityLogical });
            }
            catch
            {
                // Best-effort cleanup on a disposable environment.
            }
        }
    }

    private static async Task<string> CreateFixAsync(ServiceClientDataverseGateway gateway, Run run, string slug)
    {
        var publisher = (await gateway.ListPublishersAsync())
            .First(p => p.UniqueName == "d365agenttest");
        var uniqueName = $"FIX_FFT_{run.WorkItemId}_{slug}";
        await gateway.CreateSolutionAsync(new DataverseSolutionSpec(
            uniqueName, uniqueName, publisher.Id, $"F-102 test for {run.WorkItemId}", "1.0.0"));
        return uniqueName;
    }

    private static void EnsureTestPublisher(ServiceClient client)
    {
        var query = new QueryExpression("publisher")
        {
            ColumnSet = new ColumnSet("publisherid"),
            Criteria = { Conditions = { new ConditionExpression("uniquename", ConditionOperator.Equal, "d365agenttest") } },
        };
        if (client.RetrieveMultiple(query).Entities.Count > 0)
        {
            return;
        }

        client.Create(new Entity("publisher")
        {
            ["uniquename"] = "d365agenttest",
            ["friendlyname"] = "D365ConsultantAgent Test Publisher",
            ["customizationprefix"] = "fft",
            ["customizationoptionvalueprefix"] = 75123,
        });
    }

    private static Guid FindAnyViewId(ServiceClient client, string entityLogical)
    {
        var query = new QueryExpression("savedquery")
        {
            ColumnSet = new ColumnSet("savedqueryid"),
            Criteria = { Conditions = { new ConditionExpression("returnedtypecode", ConditionOperator.Equal, entityLogical) } },
            TopCount = 1,
        };
        return client.RetrieveMultiple(query).Entities.Single().Id;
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
            var solution = client.RetrieveMultiple(query).Entities.FirstOrDefault();
            if (solution is not null)
            {
                client.Delete("solution", solution.Id);
            }
        }
        catch
        {
            // Best-effort cleanup on a disposable environment.
        }
    }
}
