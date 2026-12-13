namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>
/// Ambient tenant of the current operation. Resolved upstream (HTTP middleware in the MCP
/// server, explicit context in jobs/tests) — never passed by hand through the domain
/// (CONVENTIONS.md §Architecture). One PostgreSQL schema per tenant.
/// </summary>
public interface ITenantContext
{
    /// <summary>PostgreSQL schema name of the current tenant (validated, lowercase).</summary>
    string TenantSchema { get; }
}
