namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>
/// Azure DevOps integration (CONVENTIONS §Architecture): repository working copies (F-203)
/// and delivery restitution — pull request + work item update (F-301). Configuration lives
/// in the <c>Ado</c> section (OrgUrl, Project, Repo, Pat); unconfigured hosts get explicit
/// errors, never crashes.
/// </summary>
public interface IWorkTracker
{
    /// <summary>Clones the repo on first call, updates the working copy afterwards. Returns the local path.</summary>
    /// <param name="discardLocalChanges">
    /// <b>true</b> : la copie est ramenée de force sur la branche distante, tout état local perdu.
    /// C'est ce qu'il faut pour indexer du code — on veut l'état publié, rien d'autre.
    ///
    /// <para><b>false</b> : on se contente de rafraîchir les références. C'est ce qu'il faut quand
    /// la copie porte du <b>travail en cours</b> : la branche d'un ticket, ou des commits qu'un
    /// consultant vient de pousser depuis Visual Studio. Confondre les deux — ce qui était le cas
    /// jusqu'au 03/08/2026 — fait qu'un simple <c>build_plugin</c> ramène la branche du ticket sur
    /// la branche source et efface l'étape précédente. Le défaut est resté invisible tant que le
    /// dépôt d'essai était vierge : sans <c>origin/main</c>, le recalage ne s'exécutait pas.</para>
    /// </param>
    Task<string> CloneOrUpdateRepoAsync(
        string repoUrl, string? branch = null, bool discardLocalChanges = true, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lit les fichiers d'un dépôt du client **par l'API REST**, sans copie de travail (F-707).
    ///
    /// <para>Le clone git ne convient pas ici : <see cref="CloneOrUpdateRepoAsync"/> lance
    /// <c>git clone</c> sans injecter d'identifiant et compte sur le gestionnaire de la machine —
    /// absent du serveur hébergé, où cloner un dépôt privé échoue (même racine que l'alerte #8).
    /// L'API REST porte le PAT du client par requête, ne laisse rien sur le disque et évite de
    /// rapatrier l'historique complet d'un dépôt pour n'en lire que les sources.</para>
    ///
    /// <para><paramref name="extensions"/> filtre côté serveur de D365ConsultantAgent (ex. <c>.cs</c>) : on ne
    /// télécharge que ce qu'on indexe.</para>
    /// </summary>
    Task<IReadOnlyList<RepositoryFile>> ReadRepositoryFilesAsync(
        string repo,
        string branch,
        IReadOnlyCollection<string> extensions,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Pushes the local source branch of the working copy to the configured ADO repo and
    /// opens (or returns the already-active) pull request toward the target branch.
    /// </summary>
    Task<WorkTrackerPullRequest> CreatePullRequestAsync(WorkTrackerPullRequestSpec spec, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds a structured comment to the work item; optionally changes its state and links the
    /// pull request (ArtifactLink) so WI ↔ PR ↔ run stay cross-referenced.
    /// </summary>
    Task<WorkTrackerWorkItemUpdate> UpdateWorkItemAsync(WorkTrackerWorkItemSpec spec, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads a work item (id, state, type, title, description) for triage (F-705). Read-only.
    /// Returns <c>null</c> when the work item does not exist. The status is what F-705 checks
    /// before allowing the agent to read the (untrusted) content — an « Active » item is one a
    /// human has already reviewed.
    /// </summary>
    Task<WorkTrackerWorkItem?> GetWorkItemAsync(string workItemId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cree un work item dans le projet du client, dans l'etat INITIAL de son processus (#100).
    ///
    /// <para><b>Pourquoi c'etait un manque.</b> Une TMA produit des tickets en continu : une
    /// anomalie decouverte en cours de route, un reste-a-faire assume, une dette de reconciliation.
    /// Sans ce geste, l'agent ne pouvait que <b>le dire dans le chat</b> — donc le perdre des que la
    /// conversation se ferme.</para>
    ///
    /// <para><b>Pourquoi l'etat initial n'est pas negociable.</b> Un agent capable de creer un
    /// ticket DEJA pret a executer pourrait se donner du travail a lui-meme, puis le relire comme
    /// une consigne : c'est une injection dont il serait sa propre source. La boucle est fermee par
    /// construction — <c>read_work_item</c> refuse le contenu d'un ticket qui n'est pas dans un
    /// etat valide par un humain, et celui-ci n'y sera jamais sans qu'une personne l'y mette.</para>
    /// </summary>
    Task<WorkTrackerCreatedWorkItem> CreateWorkItemAsync(
        WorkTrackerNewWorkItem spec, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("This work tracker cannot create work items.");

    /// <summary>
    /// Ce depot existe-t-il dans le projet Azure DevOps du client ? (#93)
    ///
    /// <para>D365ConsultantAgent sait <b>lire</b> un depot et y <b>pousser</b> ; il n'en cree pas. Un client
    /// sans code existant doit donc en avoir un, cree par quelqu'un qui en a le droit — et beaucoup
    /// d'ESN ne l'ont pas sur l'ADO de leur client. La seule chose que le produit puisse faire est
    /// de le CONSTATER tot et de le dire, au lieu de laisser un `git clone` echouer au milieu d'un
    /// ticket.</para>
    ///
    /// <para><c>null</c> = indeterminable (Ado non configure, reseau, droits) : on ne conclut pas.
    /// « Je ne sais pas » et « il n'existe pas » demandent deux actions differentes.</para>
    /// </summary>
    Task<bool?> RepositoryExistsAsync(string repo, CancellationToken cancellationToken = default) =>
        Task.FromResult<bool?>(null);
}

/// <summary>Un work item a creer. Le type doit exister dans le processus du projet (Issue, Bug...).</summary>
/// <param name="RelatedToWorkItemId">
/// Le ticket d'ou vient la demande, rattache en <c>System.LinkTypes.Related</c>. C'est ce lien qui
/// permet, six mois plus tard, de savoir POURQUOI ce ticket existe.
/// </param>
public sealed record WorkTrackerNewWorkItem(
    string Type, string Title, string Description, string? RelatedToWorkItemId = null);

/// <summary>Le work item cree : son id, son type, l'etat initial rendu par le processus, son adresse.</summary>
public sealed record WorkTrackerCreatedWorkItem(string Id, string Type, string State, string WebUrl);

/// <summary>A work item read for triage (F-705).</summary>
public sealed record WorkTrackerWorkItem(string Id, string State, string Type, string Title, string Description);

/// <summary>Un fichier lu dans un dépôt du client : chemin relatif à la racine, et contenu.</summary>
public sealed record RepositoryFile(string Path, string Content);

/// <summary>Pull request creation spec — the local branch must already hold the ticket's commits.</summary>
public sealed record WorkTrackerPullRequestSpec(
    string RepoPath,
    string SourceBranch,
    string TargetBranch,
    string Title,
    string Description,
    /// <summary>
    /// Fichiers à publier (chemin relatif → contenu texte) quand il n'existe **aucune copie de
    /// travail locale**. C'est le cas d'un serveur hébergé : le conteneur .NET d'App Service ne
    /// contient pas `git` (vérifié le 19/07/2026), et un disque partagé entre instances serait
    /// de toute façon un mauvais endroit pour une copie de travail. Le contenu part alors
    /// directement par l'API REST d'Azure DevOps. Vide = comportement historique par git CLI.
    /// </summary>
    IReadOnlyDictionary<string, string>? Files = null,
    /// <summary>
    /// Depot vise, quand ce n'est PAS celui des customizations (#97). Le code du client vit dans son
    /// depot de code, sur la branche que nomme <see cref="D365ConsultantAgent.Core.Domain.TicketBranch"/> —
    /// <c>code/&lt;WI&gt;</c> depuis #133, et pour tout ce que le client execute : C# de plugin comme
    /// web resource JavaScript. Sans cette surcharge, la seule pull request ouverte portait l'export
    /// de solution, et le code n'avait aucune revue a franchir.
    /// <c>null</c> = le depot configure dans la section Ado.
    /// </summary>
    string? Repo = null);

/// <summary>Created (or reused active) pull request.</summary>
public sealed record WorkTrackerPullRequest(int Id, string WebUrl, string SourceBranch, bool Created);

/// <summary>Work item update spec: comment always; state and PR link when provided.</summary>
public sealed record WorkTrackerWorkItemSpec(
    string WorkItemId,
    string Comment,
    string? State = null,
    int? PullRequestId = null,
    /// <summary>
    /// Les autres pull requests a rattacher, avec LEUR depot (#97) : la revue du code plugin vit
    /// dans le depot de code, pas dans celui des customizations, et un ArtifactLink pointe un
    /// couple depot + PR. Les rattacher toutes est ce qui permet, depuis le ticket, d'atteindre a
    /// la fois la solution livree et le code qui l'implemente.
    /// </summary>
    IReadOnlyList<WorkTrackerPullRequestLink>? PullRequests = null,
    /// <summary>
    /// Nouveau titre du ticket, quand la livraison etablit que l'ancien est FAUX (#100).
    ///
    /// <para>Cas reel : le ticket 201 annoncait une « erreur technique » que les traces ont
    /// infirmee. Le correctif livre, le titre restait un faux temoignage dans l'historique du
    /// client — et c'est le titre, pas le commentaire, que lira celui qui rouvre le ticket dans
    /// six mois.</para>
    ///
    /// <para>Capacite volontairement etroite : elle passe par la gate d'ecriture comme le reste,
    /// elle est journalisee, et Azure DevOps garde l'ancien titre dans son historique. Reecrire la
    /// DEMANDE d'un client n'est pas un geste anodin : il doit rester visible et reversible.</para>
    /// </summary>
    string? Title = null);

/// <summary>Une pull request a rattacher au work item : son id, et le depot qui la porte.</summary>
/// <param name="Repo">Depot de la PR. <c>null</c> = celui configure dans la section Ado.</param>
public sealed record WorkTrackerPullRequestLink(int Id, string? Repo = null);

/// <summary>
/// Result of a work item update.
///
/// <para><paramref name="StateApplied"/> is false — with the reason in <paramref name="StateError"/> —
/// when the tracker refused the target state. The delivery comment and the pull request link are
/// applied regardless: they are the traceability of the delivery, and a mis-typed state in the client
/// configuration must never be able to erase them.</para>
/// </summary>
public sealed record WorkTrackerWorkItemUpdate(
    string WorkItemId,
    string? State,
    bool PullRequestLinked,
    bool StateApplied = true,
    string? StateError = null,
    /// <summary>
    /// Le lien vers la pull request existait deja (#98). Ce n'est pas un echec : l'etat voulu est
    /// atteint. Le dire evite seulement de laisser croire qu'on vient de le poser.
    /// </summary>
    bool PullRequestAlreadyLinked = false);
