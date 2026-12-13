using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>Access to the single client profile of the current tenant schema.</summary>
public interface IClientProfileRepository
{
    /// <summary>Returns the tenant's profile, or null when the tenant is not configured yet.</summary>
    Task<ClientProfile?> GetAsync(CancellationToken cancellationToken = default);

    /// <summary>Creates or updates the tenant's profile.</summary>
    Task<ClientProfile> UpsertAsync(ClientProfile profile, CancellationToken cancellationToken = default);
}
