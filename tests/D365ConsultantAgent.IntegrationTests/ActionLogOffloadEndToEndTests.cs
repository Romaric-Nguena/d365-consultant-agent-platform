using System.Text;
using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.ControlPlane.Artifacts;
using D365ConsultantAgent.ControlPlane.Repositories;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-004 acceptance criterion, end to end on real PostgreSQL: an action-log payload above the
/// threshold is automatically offloaded to the artifact store and referenced from the journal row.
/// </summary>
[Collection("postgres")]
public class ActionLogOffloadEndToEndTests : IDisposable
{
    private sealed class FakeTenantContext : ITenantContext
    {
        public FakeTenantContext(string schema) => TenantSchema = schema;

        public string TenantSchema { get; }
    }

    private readonly PostgresContainerFixture _fixture;
    private readonly string _artifactRoot = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N"));

    public ActionLogOffloadEndToEndTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public void Dispose()
    {
        if (Directory.Exists(_artifactRoot))
        {
            Directory.Delete(_artifactRoot, recursive: true);
        }
    }

    [Fact]
    public async Task Oversized_payload_lands_in_artifact_store_and_journal_row_references_it()
    {
        const string tenant = "art_a";
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(tenant);

        var tenantContext = new FakeTenantContext(tenant);
        var artifacts = new FileSystemArtifactStore(_artifactRoot, tenantContext);
        var runId = Guid.NewGuid();
        var largePayload = $$"""{"before":"{{new string('a', 6000)}}"}""";

        await using (var db = new ControlPlaneDbContext(
            ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, tenant)))
        {
            var store = new PayloadOffloadingActionLogStore(new ActionLogStore(db), artifacts);
            await store.AppendAsync(new ActionLogEntry
            {
                RunId = runId,
                WorkItemId = "WI-9001",
                ToolName = "update_view_fetchxml",
                PayloadJson = largePayload,
            });
        }

        // Fresh context: verify what was actually persisted.
        await using (var db = new ControlPlaneDbContext(
            ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, tenant)))
        {
            var persisted = (await new ActionLogStore(db).GetByRunAsync(runId)).Should().ContainSingle().Subject;

            persisted.PayloadJson.Should().BeNull("the oversized payload must not live in the control database");
            persisted.ArtifactRef.Should().NotBeNullOrWhiteSpace();

            await using var stream = await artifacts.OpenReadAsync(persisted.ArtifactRef!);
            (await new StreamReader(stream, Encoding.UTF8).ReadToEndAsync()).Should().Be(largePayload);
        }
    }
}
