using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.Mcp.Tenancy;

/// <summary>
/// Scoped tenant of the current HTTP request, populated by <see cref="TenantResolutionMiddleware"/>
/// before anything else reads it.
/// </summary>
public sealed class RequestTenantContext : ITenantContext
{
    public string TenantSchema { get; set; } = string.Empty;
}
