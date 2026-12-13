namespace D365ConsultantAgent.Jobs;

/// <summary>
/// Azure DevOps settings (section <c>Ado</c>, F-301). The PAT comes from user-secrets or an
/// environment variable — never from the repo (I9). Scopes needed: Code Read &amp; Write,
/// Work Items Read &amp; Write.
/// </summary>
public sealed class AdoOptions
{
    public const string SectionName = "Ado";

    /// <summary>Organization URL, e.g. https://dev.azure.com/contoso.</summary>
    public string? OrgUrl { get; set; }

    /// <summary>Team project holding the customizations repo and the work items.</summary>
    public string? Project { get; set; }

    /// <summary>Customizations repository name.</summary>
    public string? Repo { get; set; }

    /// <summary>Personal access token (secret — user-secrets or env var only).</summary>
    public string? Pat { get; set; }

    /// <summary>
    /// Résolution **différée et asynchrone** du PAT (proposition #33, incrément 2). Renseignée à la
    /// place de <see cref="Pat"/> quand la valeur vit dans un coffre : le jeton n'est nécessaire
    /// qu'au moment d'appeler Azure DevOps, dans des méthodes déjà asynchrones. Le résoudre plus tôt
    /// obligeait à le faire depuis une fabrique d'injection **synchrone**, donc en bloquant un
    /// thread du pool sur un appel réseau au coffre.
    /// </summary>
    public Func<CancellationToken, Task<string?>>? PatProvider { get; set; }

    /// <summary>Le PAT effectif : la valeur de configuration, sinon la résolution différée.</summary>
    public async Task<string?> GetPatAsync(CancellationToken cancellationToken = default) =>
        string.IsNullOrWhiteSpace(Pat) && PatProvider is not null
            ? await PatProvider(cancellationToken)
            : Pat;

    /// <summary>Pull request target branch.</summary>
    public string TargetBranch { get; set; } = "main";

    /// <summary>
    /// États d'un work item qui autorisent sa **lecture** par l'agent (F-705, ADR-014) : un WI
    /// dans un de ces états signifie qu'un humain l'a déjà revu/validé. Dépend du template de
    /// process (Agile « Active », Basic « Doing », Scrum « Committed »…) — d'où la configuration.
    /// Défaut couvrant les templates courants ; surchargeable par <c>Ado:ReadyStates</c>.
    /// </summary>
    public string[] ReadyStates { get; set; } = ["Active", "Doing", "Committed", "In Progress"];

    /// <summary>
    /// Work item state set at delivery (« À valider »-equivalent). Process-template specific,
    /// so it is configuration; null = the state is left untouched unless the tool call sets one.
    /// </summary>
    public string? DeliveryState { get; set; }

    public bool IsConfigured =>
        !string.IsNullOrWhiteSpace(OrgUrl) && !string.IsNullOrWhiteSpace(Project)
        // Un PAT différé compte comme configuré : sa valeur n'est connue qu'à l'appel.
        && !string.IsNullOrWhiteSpace(Repo) && (!string.IsNullOrWhiteSpace(Pat) || PatProvider is not null);
}
