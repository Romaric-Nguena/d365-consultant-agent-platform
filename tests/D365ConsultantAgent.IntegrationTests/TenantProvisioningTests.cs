using D365ConsultantAgent.ControlPlane;
using FluentAssertions;
using Npgsql;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-002 acceptance criterion 1: initial migration applied on dockerised PostgreSQL,
/// provisioning of a second tenant schema works, and provisioning is idempotent.
/// </summary>
[Collection("postgres")]
public class TenantProvisioningTests
{
    private readonly PostgresContainerFixture _fixture;

    public TenantProvisioningTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Initial_migration_provisions_two_tenant_schemas()
    {
        var manager = new TenantSchemaManager(_fixture.ConnectionString);

        await manager.EnsureTenantAsync("prov_a");
        await manager.EnsureTenantAsync("prov_b");
        // Idempotency: re-running provisioning must not fail.
        await manager.EnsureTenantAsync("prov_a");

        foreach (var schema in new[] { "prov_a", "prov_b" })
        {
            var tables = await ListTablesAsync(schema);

            tables.Should().Contain(
                ["ff_run", "ff_actionlog", "ff_componentlock", "ff_approval", "ff_clientprofile", "ff_usage"],
                because: $"the initial migration must create every control table in schema '{schema}'");
            tables.Should().Contain(
                ControlPlaneDbContextOptionsFactory.MigrationsHistoryTableName,
                because: "the migrations history must live inside the tenant schema");
        }
    }

    [Fact]
    public async Task Invalid_schema_name_is_refused_before_touching_the_database()
    {
        var manager = new TenantSchemaManager(_fixture.ConnectionString);

        var act = () => manager.EnsureTenantAsync("bad\"; DROP SCHEMA public; --");

        await act.Should().ThrowAsync<ArgumentException>();
    }

    private async Task<List<string>> ListTablesAsync(string schema)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT table_name FROM information_schema.tables WHERE table_schema = @schema";
        command.Parameters.AddWithValue("schema", schema);

        var tables = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            tables.Add(reader.GetString(0));
        }

        return tables;
    }
}
