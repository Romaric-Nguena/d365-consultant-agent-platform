using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.Jobs;

/// <summary>
/// Copie de travail du pipeline plugin, résolue **par client** (F-707, incrément 3) : le dépôt de
/// sources que le client a déclaré, cloné à la demande.
///
/// <para>Avant, tous les clients partageaient le chemin unique <c>D365ConsultantAgent:Plugins:RepoPath</c>. Sur
/// une instance multi-client, la branche de plugin d'un client pouvait donc être créée — et livrée —
/// dans le dépôt d'un autre.</para>
///
/// <para><b>Isolation</b> : elle ne repose pas sur un filtre mais sur l'URL. Chaque client a son
/// organisation, son projet et son dépôt, donc une URL distincte, donc un dossier local distinct
/// (<see cref="IWorkTracker.CloneOrUpdateRepoAsync"/> dérive le dossier de l'URL). Il n'existe aucun
/// chemin par lequel deux clients partageraient une copie de travail.</para>
/// </summary>
public sealed class TenantPluginWorkspace : IPluginWorkspace
{
    private readonly ISourceRepoProvider _sources;
    private readonly IWorkTracker _workTracker;
    private readonly AdoOptions _ado;
    private readonly PluginPipelineOptions _options;
    private readonly IDeliveryRepoProvider _delivery;

    /// <inheritdoc />
    public string? SelectedRepo { get; private set; }

    public TenantPluginWorkspace(
        ISourceRepoProvider sources,
        IWorkTracker workTracker,
        AdoOptions ado,
        PluginPipelineOptions options,
        IDeliveryRepoProvider? delivery = null)
    {
        _sources = sources;
        _workTracker = workTracker;
        _ado = ado;
        _options = options;
        _delivery = delivery ?? new NoDeliveryRepo();
    }

    /// <summary>
    /// La copie de travail du consultant, <b>après vérification qu'elle est bien celle du client</b>.
    ///
    /// <para>Cette vérification remplace avantageusement l'isolation par dérivation d'URL : au lieu
    /// de garantir « chaque client son dossier » en en fabriquant un, on **constate** que le dossier
    /// ouvert pointe sur le bon dépôt. Une erreur de configuration devient alors un refus nommant
    /// les deux dépôts, au lieu d'un travail silencieux au mauvais endroit — la forme de défaut qui
    /// revient le plus souvent dans ce produit.</para>
    /// </summary>
    private async Task<string> ResolveConsultantWorkspaceAsync(
        string path, SourceRepo source, CancellationToken cancellationToken)
    {
        if (!Directory.Exists(Path.Combine(path, ".git")))
        {
            throw new PluginPipelineException(
                $"D365ConsultantAgent:Runner:WorkspacePath points at '{path}', which is not a git working copy. "
                + "Give the folder you opened in your IDE (the one holding .git), or drop the setting "
                + "and let D365ConsultantAgent clone the repository itself.");
        }

        var (exitCode, output) = await ProcessRunner.RunAsync(
            "git", ["remote", "get-url", "origin"], path, TimeSpan.FromMinutes(1), cancellationToken);
        var origin = exitCode == 0 ? output.Trim() : null;

        if (origin is not null && !SameRepository(origin, source.Repo))
        {
            throw new PluginPipelineException(
                $"Working copy '{path}' points at '{origin}', while the plugins repository declared "
                + $"for this client is '{source.Repo}'. Open the client's repository, or fix "
                + "D365ConsultantAgent:Runner:WorkspacePath — working in the wrong repository would raise no "
                + "error at all before delivery.");
        }

        // Un `fetch`, et rien d'autre. Il ne touche pas à l'arbre de travail — donc il ne peut rien
        // écraser — mais sans lui la copie du consultant ignore ce qui a été poussé depuis ailleurs
        // (une étape précédente, un collègue), et le `merge --ff-only` du pipeline n'aurait rien à
        // rattraper. Mesuré le 12/08 : en me passant du clone, j'avais supprimé ce rattrapage avec
        // lui, et la branche du ticket restait au commit de la veille.
        //
        // Un échec est ignoré : hors ligne, ou sans droits sur le distant, on travaille quand même
        // sur ce qu'on a — c'est un rattrapage, pas un prérequis.
        await ProcessRunner.RunAsync(
            "git", ["fetch", "--all", "--prune"], path, TimeSpan.FromMinutes(2), cancellationToken);

        // Les instructions d'agent : déposées ici, à l'ouverture de la copie, parce que c'est le
        // seul moment où l'on sait quel dossier le consultant a réellement ouvert. Elles ne sont
        // jamais versionnées dans le dépôt du client — voir AgentInstructions.
        await AgentInstructions.DeployAsync(path, cancellationToken: cancellationToken);

        // Rien de plus : c'est le pipeline qui place la branche du ticket dans CETTE copie, donc
        // elle apparaît dans l'IDE du consultant, comme il l'attend.
        return path;
    }

    /// <summary>
    /// Le dépôt d'une URL git, quelle que soit sa forme (https, ssh, avec ou sans <c>.git</c>) —
    /// on compare des noms de dépôt, pas des chaînes.
    /// </summary>
    private static bool SameRepository(string originUrl, string declaredRepo)
    {
        // Sépare sur les DEUX séparateurs : un `origin` n'est pas toujours une URL https — un chemin
        // local ou UNC est légitime (dépôt de secours, miroir interne), et ne pas le reconnaître
        // produirait un refus à tort. Trouvé par le test, pas deviné.
        var separateurs = new[] { '/', '\\' };
        var dernier = originUrl.TrimEnd(separateurs)
            .Split(separateurs, StringSplitOptions.RemoveEmptyEntries).LastOrDefault() ?? string.Empty;
        if (dernier.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
        {
            dernier = dernier[..^4];
        }

        return string.Equals(dernier, declaredRepo, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Lequel des dépôts déclarés porte le code des plugins (#83).
    ///
    /// <para><b>Ce que faisait la version précédente</b> : elle prenait <c>declared[0]</c>. Le rang
    /// portait donc une information que personne n'avait écrite — ni champ, ni libellé d'écran, ni
    /// contrôle. Constaté le 10/08/2026 sur <c>client4</c>, dont le premier dépôt déclaré est le
    /// dépôt de <b>livraison</b> : le plugin serait parti dedans, et <b>rien n'aurait échoué</b> —
    /// branche créée, compilation verte, PR ouverte. On ne l'aurait vu qu'en cherchant le code là
    /// où il n'est pas.</para>
    ///
    /// <para><b>La règle retenue n'exige aucun réglage nouveau</b>, parce que l'information existe
    /// déjà, explicitement : le dépôt de livraison est configuré à part. Un dépôt de sources qui
    /// n'est pas celui-là est un dépôt de code ; on ne commite pas des sources de plugin là où
    /// atterrissent les PR de solutions. Les deux réglages restent donc lus tels qu'ils sont
    /// écrits, aucun n'est deviné.</para>
    ///
    /// <para><b>Et quand ça reste ambigu, on refuse.</b> Plusieurs candidats après exclusion, c'est
    /// une question à laquelle la configuration ne répond pas : choisir au hasard rendrait la
    /// mauvaise cible avec l'assurance de la bonne. Le refus nomme les candidats, donc il se
    /// corrige ; un succès sur le mauvais dépôt, non.</para>
    /// </summary>
    private SourceRepo SelectPluginsRepo(IReadOnlyList<SourceRepo> declared)
    {
        if (declared.Count == 1)
        {
            return declared[0];
        }

        var deliveryRepo = _delivery.GetDeliveryRepo()?.Repo;
        var candidates = string.IsNullOrWhiteSpace(deliveryRepo)
            ? declared
            : declared.Where(r => !string.Equals(r.Repo, deliveryRepo, StringComparison.OrdinalIgnoreCase)).ToList();

        // Tout exclu : le client livre dans son propre dépôt de sources. C'est légitime, et le
        // comportement historique reste le bon — il n'y a pas d'autre candidat à proposer.
        if (candidates.Count == 0)
        {
            return declared[0];
        }

        if (candidates.Count > 1)
        {
            throw new PluginPipelineException(
                "Several source repositories could hold this client's plugins: "
                + string.Join(", ", candidates.Select(c => c.Repo))
                + ". The configuration does not say which one, and picking one at random would write "
                + "the ticket's code into the wrong repository without a single step failing. Leave "
                + "only one source repository outside the delivery repository in the client record.");
        }

        return candidates[0];
    }

    public async Task<string> GetWorkingCopyAsync(CancellationToken cancellationToken = default)
    {
        var declared = _sources.GetSourceRepos();
        if (declared.Count > 0)
        {
            var source = SelectPluginsRepo(declared);
            SelectedRepo = source.Repo;

            // La copie du CONSULTANT, quand il en a déclaré une : celle qu'il a ouverte dans son
            // IDE. Le clone dérivé de l'URL isolait les clients sur un serveur partagé (F-707) ;
            // sur un poste il n'isolait rien et **dédoublait** le dépôt — l'agent écrivait là où
            // l'humain ne regarde pas.
            if (!string.IsNullOrWhiteSpace(_options.WorkspacePath))
            {
                return await ResolveConsultantWorkspaceAsync(_options.WorkspacePath!, source, cancellationToken);
            }

            // Le runner mince reçoit l'URL déjà construite par le serveur (ADR-016) : il n'a ni
            // organisation, ni projet, ni secret. En mode direct, on la compose comme avant —
            // zéro régression.
            var url = source.CloneUrl;
            if (string.IsNullOrWhiteSpace(url))
            {
                if (string.IsNullOrWhiteSpace(_ado.OrgUrl) || string.IsNullOrWhiteSpace(_ado.Project))
                {
                    throw new PluginPipelineException(
                        "The client's Azure DevOps connection is incomplete: their source repository "
                        + "cannot be located. On a consultant workstation the server is the one that "
                        + "supplies the URL — check D365ConsultantAgent:Runner:GovernanceUrl.");
                }

                url = $"{_ado.OrgUrl!.TrimEnd('/')}/{_ado.Project}/_git/{source.Repo}";
            }

            // Le dépôt déclaré existe-t-il seulement ? (#93) Sans cette question, un client
            // onboardé sans code source échoue ici sur une erreur de `git clone` — « repository not
            // found », au milieu d'un ticket, avec un message qui parle de git et pas du produit.
            // Or la cause est en amont et la réponse n'est pas technique : D365ConsultantAgent ne CRÉE pas de
            // dépôt chez un client, et beaucoup d'ESN n'en ont de toute façon pas le droit.
            if (await _workTracker.RepositoryExistsAsync(source.Repo, cancellationToken) is false)
            {
                throw new PluginPipelineException(
                    $"Source repository '{source.Repo}' declared for this client does not exist in "
                    + $"Azure DevOps project '{_ado.Project}'. D365ConsultantAgent reads a repository and pushes to "
                    + "it, but never creates one: creating a repository at a client touches their "
                    + "naming, their permissions and the conventions of the team in place. Have someone "
                    + "entitled create it, then run again — or fix the declared name in the console "
                    + "(client record → Azure DevOps → source repositories) if it is a typo.");
            }

            // `discardLocalChanges: false` — cette copie porte la branche du ticket et, le cas
            // échéant, ce qu'un consultant vient de pousser depuis son poste. La ramener de force
            // sur la branche source effacerait l'un comme l'autre.
            return await _workTracker.CloneOrUpdateRepoAsync(
                url!, source.Branch, discardLocalChanges: false, cancellationToken);
        }

        // Repli mono-client historique : le chemin d'hôte, s'il existe vraiment.
        if (!string.IsNullOrWhiteSpace(_options.RepoPath) && Directory.Exists(_options.RepoPath))
        {
            return _options.RepoPath!;
        }

        throw new PluginPipelineException(
            "No source repository is declared for this client: set one in the console "
            + "(client record → Azure DevOps → source repositories). "
            + "Reminder: the plugin pipeline runs on the consultant's workstation, not on the hosted server.");
    }
}
