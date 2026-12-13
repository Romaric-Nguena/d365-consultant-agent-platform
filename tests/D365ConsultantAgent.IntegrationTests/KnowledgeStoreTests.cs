using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Knowledge;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>F-201: idempotent knowledge reload on real PostgreSQL (replace semantics, JSONB).</summary>
[Collection("postgres")]
public class KnowledgeStoreTests
{
    private const string Tenant = "kn_store";

    private readonly PostgresContainerFixture _fixture;

    public KnowledgeStoreTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    private static IReadOnlyList<KnowledgeComponentRecord> SampleComponents(int tables) =>
        Enumerable.Range(1, tables)
            .Select(i => new KnowledgeComponentRecord(
                "table", $"cts_table{i}", $"Table {i}", null, $$"""{"logicalName":"cts_table{{i}}"}"""))
            .Append(new KnowledgeComponentRecord("view", "Active", "Active", "cts_table1", """{"name":"Active"}"""))
            .ToList();

    [Fact]
    public async Task Reload_is_idempotent_and_replaces_content()
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);

        await using var db = new ControlPlaneDbContext(
            ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, Tenant));
        var store = new KnowledgeStore(db, TimeProvider.System);

        var first = await store.ReplaceSnapshotAsync(SampleComponents(3));
        var second = await store.ReplaceSnapshotAsync(SampleComponents(3));

        second.ComponentCount.Should().Be(first.ComponentCount, "same input converges to the same state");
        (await db.KnowledgeComponents.CountAsync()).Should().Be(4, "reload replaces, never accumulates");
        (await store.GetLatestSnapshotAsync())!.Id.Should().Be(second.Id);

        // Content change: the store follows.
        await store.ReplaceSnapshotAsync(SampleComponents(5));
        (await db.KnowledgeComponents.CountAsync()).Should().Be(6);
        (await db.KnowledgeComponents.Where(c => c.ComponentType == "view").CountAsync()).Should().Be(1);
    }
}
