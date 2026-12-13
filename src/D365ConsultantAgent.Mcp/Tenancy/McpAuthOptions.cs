namespace D365ConsultantAgent.Mcp.Tenancy;

/// <summary>
/// Mode d'authentification du serveur MCP (invariant I7).
/// </summary>
public enum McpAuthMode
{
    /// <summary>
    /// Aucune authentification — **développement local et tests uniquement**. Le tenant vient
    /// d'un en-tête fourni par l'appelant : quiconque atteint le serveur peut se faire passer
    /// pour n'importe quel client. Ne jamais exposer un serveur DevAuth sur Internet.
    /// </summary>
    DevAuth,

    /// <summary>
    /// OAuth 2.1 : le serveur est un **resource server** qui valide des jetons Entra ID. Il
    /// n'émet jamais de jeton et ne gère aucune connexion — c'est le rôle d'Entra (serveur
    /// d'autorisation). Conforme à la spécification d'autorisation MCP (RFC 9728 + RFC 8707).
    /// </summary>
    Entra,
}

/// <summary>
/// Configuration d'authentification du serveur MCP — section <c>D365ConsultantAgent:Auth</c>.
/// </summary>
public sealed class McpAuthOptions
{
    public const string SectionName = "D365ConsultantAgent:Auth";

    /// <summary>Rôles d'application reconnus (ADR-006). Un jeton doit en porter au moins un.</summary>
    public static readonly string[] KnownRoles = ["D365ConsultantAgent.Admin", "Esn.Admin", "Esn.Consultant"];

    /// <summary>Politique d'accès au MCP : rôle connu **ou** habilitation validée sur le chemin.</summary>
    public const string McpAccessPolicy = "McpAccess";

    /// <summary>
    /// Marque posée par <c>TenantResolutionMiddleware</c> quand il a validé l'habilitation d'une URL
    /// de connecteur <c>/mcp/{esn}/{env}</c> (F-1008). Elle vaut autorisation : le rattachement
    /// identité→environnement, géré dans la console, est **plus précis** qu'un rôle d'annuaire — il
    /// dit *quel* environnement, là où le rôle ne dit que « connu ». Exiger les deux obligeait à
    /// gérer chaque consultant à deux endroits (console **et** portail Entra), sans rien ajouter à
    /// la sécurité : un rôle sans rattachement n'ouvre aucun environnement.
    /// </summary>
    public const string EntitledItemKey = "d365agent.path-entitled";

    /// <summary>Portée OAuth exposée par le serveur, annoncée dans les métadonnées de ressource.</summary>
    public const string ToolsScope = "mcp:tools";

    public McpAuthMode Mode { get; set; } = McpAuthMode.DevAuth;

    /// <summary>
    /// URL publique du serveur (ex. https://d365agent-mcp.azurewebsites.net). Elle sert d'identifiant
    /// de ressource : c'est l'audience attendue dans les jetons, ce qui empêche qu'un jeton émis
    /// pour une autre API soit rejoué ici (« token passthrough »).
    /// </summary>
    public string? ServerUrl { get; set; }

    /// <summary>Autorité Entra du tenant, ex. https://login.microsoftonline.com/&lt;tid&gt;/v2.0.</summary>
    public string? Authority { get; set; }
}
