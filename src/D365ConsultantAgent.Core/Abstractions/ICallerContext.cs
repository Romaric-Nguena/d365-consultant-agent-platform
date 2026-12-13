namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>
/// Identité de l'appelant pour la requête en cours (ADR-006 étape 2, ADR-008).
///
/// Porté par le contexte plutôt que par la signature de chaque méthode : l'identité est
/// **ambiante** au traitement d'une requête, exactement comme le tenant. Ajouter un paramètre
/// `userId` à `IUsageRecorder.RecordAsync` aurait imposé de le faire traverser une quarantaine
/// de sites d'appel qui n'ont aucune raison de connaître l'utilisateur — et il aurait suffi
/// d'en oublier un pour trouer la mesure.
///
/// Alimenté depuis les revendications du jeton (serveur MCP) ou du principal Easy Auth
/// (AdminApi). Reste nul en développement local : la mesure indique alors « non attribué »,
/// jamais un utilisateur inventé.
/// </summary>
public interface ICallerContext
{
    /// <summary>Identifiant stable de l'utilisateur dans l'annuaire (revendication <c>oid</c>).</summary>
    string? UserId { get; }

    /// <summary>
    /// Application appelante (revendication <c>appid</c>/<c>azp</c>) : QUEL connecteur MCP appelle.
    /// Stable quel que soit l'utilisateur signé — c'est la clé du « connecteur dédié à un
    /// environnement » (F-701) : rattacher l'appId d'un connecteur à un tenant y route tout son
    /// trafic, sans gérer chaque testeur individuellement.
    /// </summary>
    string? AppId { get; }

    /// <summary>Nom lisible, pour les rapports d'usage. Jamais utilisé pour autoriser.</summary>
    string? UserName { get; }

    /// <summary>Annuaire Entra d'origine (revendication <c>tid</c>) : c'est lui qui désigne l'ESN.</summary>
    string? EntraTenantId { get; }
}

/// <summary>Contexte d'appelant mutable, renseigné une fois par requête.</summary>
public sealed class RequestCallerContext : ICallerContext
{
    public string? UserId { get; set; }

    public string? AppId { get; set; }

    public string? UserName { get; set; }

    public string? EntraTenantId { get; set; }
}

/// <summary>Appelant non authentifié (développement local, tâches de fond).</summary>
public sealed class AnonymousCallerContext : ICallerContext
{
    public string? UserId => null;

    public string? AppId => null;

    public string? UserName => null;

    public string? EntraTenantId => null;
}
