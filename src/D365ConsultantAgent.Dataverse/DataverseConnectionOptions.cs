namespace D365ConsultantAgent.Dataverse;

/// <summary>
/// Per-client authentication mode (session directive 13/07/2026): some clients provision an
/// app registration, others only provide a service account.
/// </summary>
public enum DataverseAuthMode
{
    /// <summary>App registration: client id + client secret (Entra application user).</summary>
    ClientSecret,

    /// <summary>Service account: username + password (OAuth ROPC, account without MFA).</summary>
    UsernamePassword,
}

/// <summary>
/// Dataverse connection settings, bound from the "Dataverse" configuration section
/// (user-secrets in dev, Key Vault in prod — invariant I9; never committed).
/// </summary>
public sealed class DataverseConnectionOptions
{
    public const string SectionName = "Dataverse";

    /// <summary>Environment URL, e.g. https://org.crm4.dynamics.com.</summary>
    public string Url { get; set; } = string.Empty;

    public DataverseAuthMode AuthMode { get; set; } = DataverseAuthMode.ClientSecret;

    /// <summary>App registration client id (ClientSecret mode) or public client id (UsernamePassword mode, optional).</summary>
    public string? ClientId { get; set; }

    public string? ClientSecret { get; set; }

    /// <summary>
    /// Résolution **différée et asynchrone** du secret (proposition #33). Renseignée à la place de
    /// <see cref="ClientSecret"/> / <see cref="Password"/> quand la valeur vit dans un coffre.
    ///
    /// <para>Pourquoi différer plutôt que résoudre à la lecture de la connexion : le secret n'est
    /// utilisé qu'au moment d'ouvrir la connexion, dans une méthode déjà asynchrone. Le résoudre
    /// plus tôt obligeait à le faire depuis une fabrique d'injection de dépendances, donc de façon
    /// **synchrone**, donc en bloquant un thread du pool sur un appel réseau. Le cache du 27/07
    /// atténuait la fréquence ; différer supprime la cause.</para>
    ///
    /// <para>C'est aussi l'esprit de I9 : ce qui circule dans les couches hautes est un
    /// **pointeur**, jamais la valeur.</para>
    /// </summary>
    public Func<CancellationToken, Task<string?>>? SecretProvider { get; set; }

    public string? Username { get; set; }

    public string? Password { get; set; }

    /// <summary>Redirect URI of the public client (UsernamePassword mode, optional).</summary>
    public string? RedirectUri { get; set; }

    /// <summary>Entra tenant id — required by pac CLI auth in ClientSecret mode (F-107).</summary>
    public string? TenantId { get; set; }
}
