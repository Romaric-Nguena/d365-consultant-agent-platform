using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace D365ConsultantAgent.ControlPlane;

/// <summary>
/// Builds per-tenant <see cref="DbContextOptions{ControlPlaneDbContext}"/>: the tenant schema is
/// injected as the connection search_path (so the schema-agnostic model and migrations resolve
/// to the tenant's tables) and the migrations history table is pinned inside the tenant schema.
/// </summary>
public static class ControlPlaneDbContextOptionsFactory
{
    public const string MigrationsHistoryTableName = "__ef_migrations_history";

    /// <summary>
    /// Nombre de tentatives sur une panne <b>transitoire</b> du plan de contrôle (#116).
    ///
    /// <para>Constaté le 18/08/2026 pendant la campagne de tests : sous une rafale d'appels,
    /// l'<b>ouverture</b> d'une connexion expirait (<c>Npgsql ---> TimeoutException</c>), et deux
    /// tools rendaient un <b>500/504 nu</b> — les mêmes repassaient verts isolément. Trois
    /// tentatives couvrent une saturation passagère du pool sans transformer une base réellement
    /// injoignable en attente interminable.</para>
    /// </summary>
    public const int MaxRetries = 3;

    /// <summary>Délai maximal entre deux tentatives — EF Core y ajoute sa propre gigue.</summary>
    public static readonly TimeSpan RetryDelay = TimeSpan.FromSeconds(5);

    public static DbContextOptions<ControlPlaneDbContext> Create(string baseConnectionString, string tenantSchema)
    {
        TenantSchemaName.Validate(tenantSchema);

        var connectionString = new NpgsqlConnectionStringBuilder(baseConnectionString)
        {
            SearchPath = tenantSchema,
        }.ConnectionString;

        var builder = new DbContextOptionsBuilder<ControlPlaneDbContext>();
        builder.UseNpgsql(
            connectionString,
            npgsql =>
            {
                npgsql.MigrationsHistoryTable(MigrationsHistoryTableName, tenantSchema);
                npgsql.EnableRetryOnFailure(MaxRetries, RetryDelay, errorCodesToAdd: null);
            });

        return builder.Options;
    }
}
