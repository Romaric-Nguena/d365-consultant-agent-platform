using System.Text;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;
using FluentAssertions;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk.Query;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-105 acceptance criteria on the real Dev environment: upsert (create then update) and
/// publish work; a non-conforming name is a blocking warning.
/// </summary>
[Trait("Category", "RequiresDataverse")]
public class RealWebResourceTests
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

    private sealed class NoProfile : IClientProfileRepository
    {
        public Task<ClientProfile?> GetAsync(CancellationToken ct = default) => Task.FromResult<ClientProfile?>(null);

        public Task<ClientProfile> UpsertAsync(ClientProfile p, CancellationToken ct = default) =>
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
    public async Task Upsert_update_publish_and_blocking_naming_on_the_real_environment()
    {
        var options = DataverseTestConfiguration.Load();
        using var client = new ServiceClient(DataverseConnectionStringBuilder.Build(options));
        client.IsReady.Should().BeTrue(client.LastError);
        using var gateway = new ServiceClientDataverseGateway(options);

        var suffix = Random.Shared.Next(1000, 9999).ToString();
        var name = $"fft_/js/e2e_{suffix}.js";
        string? fix = null;
        Guid? webResourceId = null;

        try
        {
            var run = new Run { WorkItemId = $"WI{suffix}" };
            var publisher = (await gateway.ListPublishersAsync()).First(p => p.UniqueName == "d365agenttest");
            fix = $"FIX_FFT_WI{suffix}_wr_e2e";
            await gateway.CreateSolutionAsync(new DataverseSolutionSpec(fix, fix, publisher.Id, "F-105 E2E", "1.0.0"));
            run.FixSolutionUniqueName = fix;

            var service = new WebResourceService(
                new FakeRuns { Run = run }, new NoProfile(), gateway, new NoopJournal(), new NoopUsage());

            // Create.
            var created = await service.UpsertAsync(run.Id, new UpsertWebResourceInput(name, "console.log('v1');"));
            created.Created.Should().BeTrue();
            webResourceId = created.WebResourceId;

            // Update (same name → same id).
            var updated = await service.UpsertAsync(run.Id, new UpsertWebResourceInput(name, "console.log('v2');"));
            updated.Created.Should().BeFalse();
            updated.WebResourceId.Should().Be(created.WebResourceId);

            // Publish, then read back: retrieve returns the published content.
            await service.PublishAsync(run.Id, name);

            var stored = client.Retrieve("webresource", created.WebResourceId, new ColumnSet("content"));
            Encoding.UTF8.GetString(Convert.FromBase64String(stored.GetAttributeValue<string>("content")))
                .Should().Contain("v2", "publishing must make the updated content live");

            // In the FIX.
            var components = await gateway.GetSolutionComponentsAsync(fix);
            components.Should().Contain(c => c.ComponentType == 61 && c.ObjectId == created.WebResourceId);

            // Non-conforming name (fallback: publisher prefix) → blocking warning.
            var refused = () => service.UpsertAsync(run.Id, new UpsertWebResourceInput("rogue_/js/hack.js", "x();"));
            (await refused.Should().ThrowAsync<NamingConventionViolationException>())
                .Which.Message.Should().Contain("fft_");

            // F-204c: unsupported JS pattern → refused, nothing written to Dataverse.
            var dirtyName = $"fft_/js/dirty_{suffix}.js";
            var linted = () => service.UpsertAsync(run.Id,
                new UpsertWebResourceInput(dirtyName, "function f() { var v = Xrm.Page.getAttribute('name'); }"));
            (await linted.Should().ThrowAsync<WebResourceLintException>())
                .Which.Message.Should().Contain("Xrm.Page");
            (await gateway.GetWebResourceAsync(dirtyName)).Should().BeNull(
                "the refused web resource must not exist in Dataverse");

            // The corrected script passes and lands in the FIX.
            var corrected = await service.UpsertAsync(run.Id, new UpsertWebResourceInput(
                dirtyName, "function f(ctx) { var v = ctx.getFormContext().getAttribute('name'); }"));
            corrected.Created.Should().BeTrue();
            try
            {
                client.Delete("webresource", corrected.WebResourceId);
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
        finally
        {
            TryDeleteSolution(client, fix);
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
