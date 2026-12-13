using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.Mcp.Tenancy;

/// <summary>
/// Fixed tenant for single-tenant hosts (stdio local development): the tenant comes from
/// configuration (D365ConsultantAgent:DefaultTenant), not from the transport.
/// </summary>
public sealed class StaticTenantContext : ITenantContext
{
    public StaticTenantContext(string tenantSchema)
    {
        TenantSchema = tenantSchema;
    }

    public string TenantSchema { get; }
}
