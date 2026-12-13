using System.Text.RegularExpressions;

namespace D365ConsultantAgent.ControlPlane;

/// <summary>
/// Validation of tenant schema names. Schema names end up in DDL (`CREATE SCHEMA`) and in the
/// connection search_path, so they are strictly whitelisted: lowercase ASCII identifier,
/// no reserved PostgreSQL schemas.
/// </summary>
public static partial class TenantSchemaName
{
    private static readonly string[] ReservedSchemas = ["public", "information_schema"];

    [GeneratedRegex("^[a-z][a-z0-9_]{0,62}$")]
    private static partial Regex ValidPattern();

    /// <summary>Throws <see cref="ArgumentException"/> when the name is not a safe tenant schema name.</summary>
    public static void Validate(string tenantSchema)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tenantSchema);

        if (!ValidPattern().IsMatch(tenantSchema))
        {
            throw new ArgumentException(
                $"'{tenantSchema}' is not a valid tenant schema name (expected: ^[a-z][a-z0-9_]{{0,62}}$).",
                nameof(tenantSchema));
        }

        if (ReservedSchemas.Contains(tenantSchema) || tenantSchema.StartsWith("pg_", StringComparison.Ordinal))
        {
            throw new ArgumentException(
                $"'{tenantSchema}' is a reserved PostgreSQL schema and cannot be used as a tenant schema.",
                nameof(tenantSchema));
        }
    }
}
