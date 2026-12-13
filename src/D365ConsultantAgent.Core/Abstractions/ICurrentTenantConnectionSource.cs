namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>
/// Fournit la configuration de connexion **du tenant courant** (F-701), sans coupler les couches
/// Dataverse et Azure DevOps à la base de contrôle. Renvoie le JSON brut de connexions du profil
/// client (<c>ClientProfile.ConnectionsJson</c> — sections <c>dataverse</c> ET <c>ado</c>), ou
/// <c>null</c> si le tenant n'en a pas — auquel cas l'appelant retombe sur la connexion d'instance
/// (comportement d'avant F-701, zéro régression).
/// </summary>
public interface ICurrentTenantConnectionSource
{
    /// <summary>JSON de connexions du tenant courant (dataverse + ado), ou <c>null</c>.</summary>
    string? GetConnectionsJson();
}
