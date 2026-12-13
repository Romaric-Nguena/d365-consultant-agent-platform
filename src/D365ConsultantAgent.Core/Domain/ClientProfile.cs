namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Per-client configuration injected into agent context (cadrage §8.2):
/// publisher whitelist and default, naming conventions, write scope, sensitive components.
/// One profile per tenant schema. Structured JSON columns keep the shape flexible
/// until the admin console (F-401) formalises them.
/// </summary>
public class ClientProfile
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Display name of the client.</summary>
    public required string Name { get; set; }

    /// <summary>Unique name of the default Dataverse publisher proposed at G1.</summary>
    public string? DefaultPublisher { get; set; }

    /// <summary>JSON array of allowed publisher unique names (whitelist, invariant I8).</summary>
    public string? AllowedPublishersJson { get; set; }

    /// <summary>JSON object describing naming conventions (prefixes, web resource scheme, ...).</summary>
    public string? NamingConventionsJson { get; set; }

    /// <summary>JSON object describing the component write scope (matrix of cadrage §3.3).</summary>
    public string? WriteScopeJson { get; set; }

    /// <summary>
    /// Per-tenant connection settings (F-401): Dataverse/ADO endpoints and secret POINTERS
    /// (Key Vault / user-secrets references) — secret values never reach the database (I9).
    /// </summary>
    public string? ConnectionsJson { get; set; }

    /// <summary>Suspended tenants refuse every write tool immediately (cadrage §10.1).</summary>
    public bool IsSuspended { get; set; }

    /// <summary>
    /// Date d'<b>archivage</b> du client, ou <c>null</c> s'il est vivant (#82).
    ///
    /// <para><b>Archivé n'est pas suspendu.</b> Suspendu est temporaire — impayé, incident, pause —
    /// et on compte reprendre. Archivé est définitif : la mission est finie, l'environnement jetable
    /// est mort. Les deux coupent les écritures ; ce qui les sépare est ce qu'on en attend, et
    /// c'est pour cela que la console ne doit pas les présenter pareil.</para>
    ///
    /// <para><b>Une date, pas un booléen</b>, parce que la seule question qu'on se pose devant une
    /// liste d'archives est « depuis quand ? ». Un booléen l'aurait perdue.</para>
    ///
    /// <para><b>Rien n'est detruit</b>, et c'est la condition qui rend l'archivage acceptable :
    /// le journal I5 est append-only, effacer un client emporterait son audit, ses runs et ses
    /// approbations — dont l'instantané des 6 216 composants d'un environnement qui n'existe plus.
    /// L'archive sort des listes par défaut ; elle reste consultable.</para>
    /// </summary>
    public DateTime? ArchivedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
