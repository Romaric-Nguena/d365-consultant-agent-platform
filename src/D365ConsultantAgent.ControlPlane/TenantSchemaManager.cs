using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace D365ConsultantAgent.ControlPlane;

/// <summary>
/// Provisions tenant schemas: creates the PostgreSQL schema when missing, then applies the
/// versioned EF Core migrations inside it. Idempotent — safe to call on every tenant resolution
/// or during onboarding (F-401).
/// </summary>
public sealed class TenantSchemaManager
{
    private readonly string _baseConnectionString;

    public TenantSchemaManager(string baseConnectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseConnectionString);
        _baseConnectionString = baseConnectionString;
    }

    public async Task EnsureTenantAsync(string tenantSchema, CancellationToken cancellationToken = default)
    {
        TenantSchemaName.Validate(tenantSchema);

        await using (var connection = new NpgsqlConnection(_baseConnectionString))
        {
            await connection.OpenAsync(cancellationToken);
            await using var command = connection.CreateCommand();
            // Identifier is validated above (strict whitelist), quoting keeps PostgreSQL honest.
            command.CommandText = $"CREATE SCHEMA IF NOT EXISTS \"{tenantSchema}\"";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }

        var options = ControlPlaneDbContextOptionsFactory.Create(_baseConnectionString, tenantSchema);
        await using var db = new ControlPlaneDbContext(options);
        await db.Database.MigrateAsync(cancellationToken);
    }
}
