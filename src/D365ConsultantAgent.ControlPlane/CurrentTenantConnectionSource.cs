using D365ConsultantAgent.Core.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace D365ConsultantAgent.ControlPlane;

/// <summary>
/// Lit les connexions du tenant courant (Dataverse + Azure DevOps) depuis son
/// <see cref="ClientProfile"/> (F-701). Le <see cref="ControlPlaneDbContext"/> est déjà lié au
/// tenant courant (search_path), donc la lecture cible bien le bon client. Retourne <c>null</c>
/// si le tenant n'a pas de connexion propre — les couches Dataverse/ADO retombent alors sur la
/// connexion d'instance (zéro régression).
/// </summary>
public sealed class CurrentTenantConnectionSource : ICurrentTenantConnectionSource
{
    private readonly ControlPlaneDbContext _db;

    public CurrentTenantConnectionSource(ControlPlaneDbContext db)
    {
        _db = db;
    }

    public string? GetConnectionsJson() =>
        _db.ClientProfiles.AsNoTracking().Select(p => p.ConnectionsJson).FirstOrDefault();
}
