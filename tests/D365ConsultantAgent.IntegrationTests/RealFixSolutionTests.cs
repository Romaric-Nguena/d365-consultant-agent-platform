using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;
using FluentAssertions;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Query;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-101 acceptance criterion 1 on the real Dev environment: the FIX solution is created with
/// the chosen (whitelisted) publisher. Provisions a test publisher when absent, cleans up the
/// solution container afterwards (deleting the FIX never deletes components — cadrage §8.1).
/// </summary>
[Trait("Category", "RequiresDataverse")]
public class RealFixSolutionTests
{
    private const string TestPublisherUniqueName = "d365agenttest";
    private const string TestPublisherPrefix = "fft";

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

    private sealed class FakeProfiles : IClientProfileRepository
    {
        public Task<ClientProfile?> GetAsync(CancellationToken ct = default) =>
            Task.FromResult<ClientProfile?>(new ClientProfile
            {
                Name = "D365ConsultantAgent Test",
                DefaultPublisher = TestPublisherUniqueName,
                AllowedPublishersJson = $"""["{TestPublisherUniqueName}"]""",
            });

        public Task<ClientProfile> UpsertAsync(ClientProfile p, CancellationToken ct = default) =>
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
    public async Task Fix_solution_is_created_in_the_real_environment_with_the_chosen_publisher()
    {
        var options = DataverseTestConfiguration.Load();
        using var client = new ServiceClient(DataverseConnectionStringBuilder.Build(options));
        client.IsReady.Should().BeTrue(client.LastError);

        EnsureTestPublisher(client);

        var run = new Run { WorkItemId = $"WI{Random.Shared.Next(100000, 999999)}", Summary = "F-101 smoke test" };
        using var gateway = new ServiceClientDataverseGateway(options);
        var service = new FixSolutionService(
            new FakeRuns { Run = run }, new NoopRunRepository(), new FakeProfiles(), gateway, new NoopJournal(), new NoopUsage());

        var result = await service.CreateFixSolutionAsync(run.Id, "smoke_test");

        try
        {
            result.UniqueName.Should().Be($"FIX_FFT_{run.WorkItemId}_smoke_test");
            result.PublisherUniqueName.Should().Be(TestPublisherUniqueName);

            // The solution really exists in the environment, attached to the chosen publisher.
            var query = new QueryExpression("solution")
            {
                ColumnSet = new ColumnSet("uniquename", "publisherid"),
                Criteria = { Conditions = { new ConditionExpression("uniquename", ConditionOperator.Equal, result.UniqueName) } },
            };
            var stored = client.RetrieveMultiple(query).Entities.Should().ContainSingle().Subject;
            stored.GetAttributeValue<EntityReference>("publisherid").Name.Should().Contain("D365ConsultantAgent");
        }
        finally
        {
            // Delete the FIX container (never the components) to keep the environment clean.
            client.Delete("solution", result.SolutionId);
        }
    }

    private static void EnsureTestPublisher(ServiceClient client)
    {
        var query = new QueryExpression("publisher")
        {
            ColumnSet = new ColumnSet("publisherid"),
            Criteria = { Conditions = { new ConditionExpression("uniquename", ConditionOperator.Equal, TestPublisherUniqueName) } },
        };
        if (client.RetrieveMultiple(query).Entities.Count > 0)
        {
            return;
        }

        client.Create(new Entity("publisher")
        {
            ["uniquename"] = TestPublisherUniqueName,
            ["friendlyname"] = "D365ConsultantAgent Test Publisher",
            ["customizationprefix"] = TestPublisherPrefix,
            ["customizationoptionvalueprefix"] = 75123,
        });
    }
}
