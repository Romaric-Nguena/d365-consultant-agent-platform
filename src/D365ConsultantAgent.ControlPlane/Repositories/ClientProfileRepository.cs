using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace D365ConsultantAgent.ControlPlane.Repositories;

/// <summary>One client profile per tenant schema (cadrage §8.2).</summary>
public sealed class ClientProfileRepository : IClientProfileRepository
{
    private readonly ControlPlaneDbContext _db;

    public ClientProfileRepository(ControlPlaneDbContext db)
    {
        _db = db;
    }

    public Task<ClientProfile?> GetAsync(CancellationToken cancellationToken = default)
    {
        return _db.ClientProfiles.AsNoTracking().FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<ClientProfile> UpsertAsync(ClientProfile profile, CancellationToken cancellationToken = default)
    {
        var existing = await _db.ClientProfiles.FirstOrDefaultAsync(cancellationToken);
        if (existing is null)
        {
            _db.ClientProfiles.Add(profile);
            await _db.SaveChangesAsync(cancellationToken);
            return profile;
        }

        profile.Id = existing.Id;
        profile.CreatedAtUtc = existing.CreatedAtUtc;
        profile.UpdatedAtUtc = DateTime.UtcNow;
        _db.Entry(existing).CurrentValues.SetValues(profile);
        await _db.SaveChangesAsync(cancellationToken);
        return existing;
    }
}
