using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.Jobs;

/// <summary>
/// Copie de travail du dépôt de personnalisations, résolue <b>par client</b> — pendant exact de
/// <see cref="TenantPluginWorkspace"/> pour la livraison.
///
/// <para>Trouvé le 03/08/2026 en livrant T5 : le serveur hébergé répondait « Git snapshots are
/// disabled ». Le diagnostic a mené plus loin que le symptôme. D'abord parce que le serveur
/// hébergé n'a <b>ni git ni pac</b> — mesuré par <c>get_server_info</c>, pas supposé : la livraison
/// ne peut donc pas s'y exécuter, quel que soit le chemin configuré. Elle appartient au poste, comme
/// la compilation (ADR-016). Ensuite parce que le chemin unique <c>D365ConsultantAgent:Snapshots:RepoPath</c>
/// aurait, sur le poste, rejoué le défaut F-707 : un consultant sert plusieurs clients, et un
/// chemin partagé aurait déposé la FIX de l'un dans le dépôt de l'autre.</para>
/// </summary>
public sealed class TenantSnapshotWorkspace : ISnapshotWorkspace
{
    private readonly IDeliveryRepoProvider _delivery;
    private readonly IWorkTracker _workTracker;
    private readonly AdoOptions _ado;
    private readonly SnapshotOptions _options;
    private readonly Func<bool> _hostCanClone;

    /// <param name="hostCanClone">
    /// Injectable pour que la règle se vérifie sans dépendre du PATH de la machine qui joue les
    /// tests : c'est elle qui décide si le serveur hébergé tente un clonage ou prend la voie REST.
    /// </param>
    public TenantSnapshotWorkspace(
        IDeliveryRepoProvider delivery,
        IWorkTracker workTracker,
        AdoOptions ado,
        SnapshotOptions options,
        Func<bool>? hostCanClone = null)
    {
        _delivery = delivery;
        _workTracker = workTracker;
        _ado = ado;
        _options = options;
        _hostCanClone = hostCanClone ?? (() => RunnerCapabilities.HasGit);
    }

    /// <summary>
    /// Deux conditions, et la seconde est celle qu'on a failli oublier : il faut un dépôt déclaré
    /// <b>et</b> un hôte qui sache cloner. Le serveur hébergé remplit la première et pas la
    /// seconde ; le déclarer « disponible » l'aurait envoyé tenter un clonage impossible, alors
    /// qu'il a une autre voie — pousser le rapport par l'API REST d'Azure DevOps.
    ///
    /// <para>Le chemin d'hôte configuré, lui, se suffit : s'il existe déjà sur le disque, c'est
    /// qu'il a été cloné par quelqu'un.</para>
    /// </summary>
    public bool Enabled =>
        (_delivery.GetDeliveryRepo() is not null && _hostCanClone())
        || !string.IsNullOrWhiteSpace(_options.RepoPath);

    public async Task<string> GetWorkingCopyAsync(CancellationToken cancellationToken = default)
    {
        var repo = _delivery.GetDeliveryRepo();
        if (repo is not null)
        {
            var url = repo.CloneUrl;
            if (string.IsNullOrWhiteSpace(url))
            {
                if (string.IsNullOrWhiteSpace(_ado.OrgUrl) || string.IsNullOrWhiteSpace(_ado.Project))
                {
                    throw new InvalidOperationException(
                        "The client's Azure DevOps connection is incomplete: their customisations "
                        + "repository cannot be located. On a consultant workstation the server is the "
                        + "one that supplies the URL — check D365ConsultantAgent:Runner:GovernanceUrl.");
                }

                url = $"{_ado.OrgUrl!.TrimEnd('/')}/{_ado.Project}/_git/{repo.Repo}";
            }

            // `discardLocalChanges: false` — cette copie porte la branche de livraison du ticket, et
            // les snapshots s'y empilent d'un appel à l'autre. La recaler effacerait le précédent.
            return await _workTracker.CloneOrUpdateRepoAsync(
                url!, repo.Branch, discardLocalChanges: false, cancellationToken);
        }

        if (!string.IsNullOrWhiteSpace(_options.RepoPath) && Directory.Exists(_options.RepoPath))
        {
            return _options.RepoPath!;
        }

        throw new InvalidOperationException(
            "No customisations repository is declared for this client: set it in the console "
            + "(fiche client → Azure DevOps → dépôt de livraison). "
            + "Rappel : le dépaquetage s'exécute sur le poste du consultant — le serveur hébergé n'a ni git ni pac.");
    }
}
