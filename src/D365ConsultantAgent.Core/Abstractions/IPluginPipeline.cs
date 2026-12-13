namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>
/// Plugin delivery pipeline (F-502): scaffold from conforming templates, build, unit tests,
/// deployment and step registration. The templates encode the rules Microsoft documents
/// (SDK-style net462, plugin package — never ILMerge, business logic in a Services layer);
/// filtering attributes are mandatory at registration (proposition #11, Learn-verified).
/// </summary>
public interface IPluginPipeline
{
    /// <summary>Creates the ticket branch in the plugins repo and returns the working copy path.</summary>
    Task<PluginBranchResult> CreateBranchAsync(Guid runId, CancellationToken cancellationToken = default);

    /// <summary>Generates a conforming plugin (project + PluginBase + plugin + service) and commits it.</summary>
    Task<PluginScaffoldResult> ScaffoldAsync(Guid runId, ScaffoldPluginInput input, CancellationToken cancellationToken = default);

    /// <summary>
    /// Genere une web resource JavaScript conforme dans le depot de sources du client
    /// (<c>WebResources/Scripts/&lt;table&gt;/</c>), et la commite.
    /// </summary>
    Task<WebResourceScaffoldResult> ScaffoldWebResourceAsync(
        Guid runId, ScaffoldWebResourceInput input, CancellationToken cancellationToken = default);

    /// <summary>Writes files into the working copy and commits them (agent-authored business logic).</summary>
    /// <param name="deletedPaths">
    /// Fichiers a <b>supprimer</b> du depot du client. Sans eux, un refactor — renommer une classe,
    /// deplacer un fichier — devait sortir du chemin outille (#75, constate le 04/08/2026 en
    /// realignant le plugin de T5c).
    /// </param>
    Task<PluginCommitResult> CommitFilesAsync(
        Guid runId, IReadOnlyList<PluginFile> files, string message,
        IReadOnlyList<string>? deletedPaths = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Patch <b>cible</b> d'une source d'application canvas (<c>.pa.yaml</c>) dans le depot du
    /// client, puis commit (ADR-022).
    ///
    /// <para>Aucun mecanisme de deploiement nouveau : une fois l'integration Git de Power Platform
    /// activee cote client, le <c>.pa.yaml</c> est <b>un fichier de plus dans le depot</b>. On passe
    /// donc par le meme chemin que le C# d'un plugin — donc par le garde-fou de formatage (#96) et
    /// la detection de regression (#99), gratuitement.</para>
    /// </summary>
    Task<CanvasSourcePatchResult> PatchCanvasSourceAsync(
        Guid runId, CanvasSourcePatchInput input, CancellationToken cancellationToken = default);

    /// <summary>dotnet build of the plugin project. A failure returns the compiler output.</summary>
    Task<PluginBuildResult> BuildAsync(Guid runId, string projectPath, CancellationToken cancellationToken = default);

    /// <summary>dotnet test of the test project (FakeXrmEasy lives in the client repo, not here).</summary>
    Task<PluginBuildResult> RunTestsAsync(Guid runId, string testProjectPath, CancellationToken cancellationToken = default);
}

/// <summary>Assembly deployment: build then SDK registration of the assembly and its types.</summary>
public interface IPluginDeployer
{
    Task<PluginDeployResult> DeployAsync(
        Guid runId,
        string projectPath,
        IReadOnlyList<string> pluginTypeNames,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Enregistre un plugin **déjà construit**, lu depuis le magasin d'artefacts (proposition #36).
    ///
    /// <para><see cref="DeployAsync"/> fusionne compilation et enregistrement : il exige donc un SDK
    /// .NET et une copie de travail, ce qui le réserve au poste consultant. Or l'enregistrement seul
    /// n'a besoin que des octets et d'une connexion Dataverse — que le serveur hébergé possède.
    /// Séparer les deux permet à *qui construit* de ne plus être *qui enregistre* : un pipeline
    /// Azure DevOps, ou plus tard un runner distribué, produit l'artefact et D365ConsultantAgent le pose.</para>
    ///
    /// <para>Le format est reconnu au contenu : archive (plugin package avec dépendances) ou
    /// assembly seul. Le nom unique du paquet reçoit le préfixe de l'éditeur de la FIX, comme dans
    /// le chemin local — Dataverse l'exige (invariant I8).</para>
    /// </summary>
    Task<PluginDeployResult> RegisterFromArtifactAsync(
        Guid runId,
        string artifactRef,
        IReadOnlyList<string> pluginTypeNames,
        CancellationToken cancellationToken = default);
}

/// <summary>Result of a plugin deployment: the assembly and the registered plugin types.</summary>
public sealed record PluginDeployResult(
    bool Succeeded,
    string ProjectPath,
    Guid AssemblyId,
    IReadOnlyList<string> PluginTypeNames,
    string Message,
    /// <summary>
    /// Les noms logiques cites par le code que l'environnement ne connait pas (#84). Non bloquant :
    /// l'assembly est deployee. Mais un plugin ecrit pour un AUTRE environnement se deploie sans
    /// erreur et echoue a la premiere execution, chez l'utilisateur final — et jusqu'ici rien dans
    /// la chaine ne posait la question.
    /// </summary>
    string? SchemaWarning = null);

/// <summary>Registration of a plugin step (separate concern: it writes to Dataverse).</summary>
public interface IPluginRegistrationService
{
    Task<PluginStepResult> RegisterStepAsync(Guid runId, RegisterStepInput input, CancellationToken cancellationToken = default);

    /// <summary>
    /// Disables (or re-enables) an existing plugin step by name (F-706). The disabled state is
    /// added to the run's FIX so it travels with the delivery. A missing step is refused cleanly.
    /// </summary>
    Task<PluginStepChangeResult> DisableStepAsync(Guid runId, string stepName, bool disable, CancellationToken cancellationToken = default);

    /// <summary>Removes an existing plugin step by name (F-706). A missing step is refused cleanly.</summary>
    Task<PluginStepChangeResult> RemoveStepAsync(Guid runId, string stepName, CancellationToken cancellationToken = default);
}

/// <summary>Result of disabling/removing a plugin step (F-706).</summary>
public sealed record PluginStepChangeResult(string StepName, Guid StepId, string Operation);

/// <summary>A file to write in the plugins working copy (path relative to the repo root).</summary>
public sealed record PluginFile(string RelativePath, string Content);

/// <summary>Ce qu'on demande de changer dans une source canvas : un controle, une propriete, une formule.</summary>
/// <param name="FilePath">
/// Chemin du <c>.pa.yaml</c> **relatif au depot**. Seuls les fichiers d'un dossier <c>Src</c> sont
/// du source : les autres fichiers d'un <c>.msapp</c> ne sont pas stables entre sauvegarde et
/// rechargement, et les traiter comme du source produirait des changements perdus sans avertissement.
/// </param>
public sealed record CanvasSourcePatchInput(
    string FilePath, string ControlName, string PropertyName, string Formula);

/// <summary>Ce qu'un patch de source canvas a change, et ou.</summary>
/// <param name="Pushed">
/// Le patch a-t-il atteint le depot **distant**. Un commit reste sur un poste est invisible de tous —
/// et pour une source canvas c'est pire qu'ailleurs : tant qu'il n'est pas pousse, la plateforme ne
/// le reprendra jamais a la synchronisation (lecon #59).
/// </param>
public sealed record CanvasSourcePatchResult(
    string FilePath,
    string ControlName,
    string PropertyName,
    string PreviousFormula,
    string NewFormula,
    string? CommitId,
    bool Pushed,
    string Message,
    string? PushError = null);

/// <summary>Input of scaffold_plugin: naming follows the client conventions (ESN/client profile).</summary>
/// <param name="HandlerName">
/// Le nom de l'<b>objectif</b>, pas de l'etape : l'etape, elle, tire son nom du message et du stade
/// (<c>PostUpdate</c>). Une etape porte plusieurs objectifs au fil des annees ; c'est l'objectif qui
/// est l'unite de travail d'un ticket.
/// </param>
public sealed record ScaffoldPluginInput(
    string ProjectDirectory,
    string AssemblyName,
    string Namespace,
    string TableLogicalName,
    string Message,
    string HandlerName,
    string Stage = "PostOperation",
    string? Description = null);

/// <param name="Kind">« form » ou « ribbon ».</param>
/// <param name="Namespace">
/// L'objet de namespace global du client, ex. <c>Contoso</c>. Un seul par client : c'est ce qui evite
/// que deux scripts se marchent dessus dans la page.
/// </param>
public sealed record ScaffoldWebResourceInput(
    string TableLogicalName,
    string Kind,
    string Namespace,
    string Prefix,
    string? Description = null);

/// <param name="WebResourceName">
/// Le nom Dataverse a passer a <c>upsert_webresource</c>. Il suit la convention du client, PAS le
/// nom du fichier tel qu'on le trouverait dans un projet historique : les deux different souvent, et
/// c'est celui-ci que la plateforme accepte.
/// </param>
public sealed record WebResourceScaffoldResult(
    string RepoRelativePath,
    string WebResourceName,
    string? CommitId,
    bool Pushed = false,
    string? PushError = null);

public sealed record PluginBranchResult(string Branch, string RepoPath, bool Created, string? Repo = null);

/// <param name="Pushed">
/// Le code a-t-il atteint le dépôt <b>distant</b> du client. Un commit qui reste sur un poste est
/// invisible de tous : ni revue, ni sauvegarde, ni reprise par un collègue. Le dire explicitement
/// évite de croire livré ce qui ne l'est pas (proposition #59).
/// </param>
/// <param name="StepClassName">La classe d'etape qui portera l'objectif, ex. <c>PostUpdate</c>.</param>
/// <param name="HandlerRegistered">
/// L'objectif a-t-il ete ajoute a la liste de l'etape. <b>False</b> quand l'etape existait deja et
/// que sa liste n'a pas pu etre reconnue — on ne reecrit jamais du code client a l'aveugle ; le
/// consultant recoit alors la ligne exacte a poser lui-meme.
/// </param>
public sealed record PluginScaffoldResult(
    string Branch,
    IReadOnlyList<string> FilesWritten,
    string ProjectPath,
    string? CommitId,
    bool Pushed = false,
    string? PushError = null,
    string? StepClassName = null,
    bool HandlerRegistered = true,
    string? ManualStep = null,
    bool ObjectiveReused = false);

/// <param name="FilesDeleted">
/// Ce qui a <b>reellement</b> ete supprime. Un chemin deja absent n'y figure pas et ne fait pas
/// echouer l'appel : rejouer un ticket de refactor doit rester possible.
/// </param>
/// <param name="FormattingWarnings">
/// Les fichiers ecrits dont une ligne est manifestement trop longue pour etre relue (#96). Le C#
/// dans ce cas est <b>refuse</b> avant d'arriver ici ; ce qui remonte est ce qu'on tolere — un .js
/// minifie, par exemple — mais qu'on refuse de laisser passer en silence.
/// </param>
/// <param name="Repo">
/// Le dépôt de code où le commit a atterri (#133). Il voyage dans le journal parce que la livraison
/// en a besoin : sans lui, la pull request de revue ne pouvait être ouverte que si le run avait
/// appelé <c>create_plugin_branch</c> — donc jamais pour un ticket qui ne produit que du
/// JavaScript. La branche partait alors sur le distant sans que personne ne soit invité à la relire.
/// </param>
public sealed record PluginCommitResult(
    IReadOnlyList<string> FilesWritten, string? CommitId, bool Changed,
    bool Pushed = false, string? PushError = null,
    IReadOnlyList<string>? FilesDeleted = null,
    IReadOnlyList<string>? LeftAside = null,
    IReadOnlyList<string>? FormattingWarnings = null,
    string? Repo = null);

/// <summary>Result of a build or a test run: the output is kept for the delivery report.</summary>
/// <param name="ArtifactRef">Le journal de la commande, archivé même en cas d'échec.</param>
/// <param name="AssemblyArtifactRef">
/// L'assembly produite, archivée après une compilation réussie — <c>null</c> pour un run de tests
/// ou une compilation en échec.
///
/// <para>C'est <b>le passage de relais</b> entre le poste et le serveur (ADR-016, #36) : la machine
/// compile, le serveur enregistre dans Dataverse avec le secret du coffre. Sans cet artefact, les
/// deux moitiés ne peuvent pas se parler — <c>upsert_plugin_assembly</c> attendait une référence
/// que rien ne produisait, et <c>deploy_plugin</c> exigeait copie de travail ET identifiants
/// Dataverse dans le même processus, c'est-à-dire le modèle que l'ADR abolit. Constaté en jouant
/// T5 le 03/08/2026.</para>
/// </param>
public sealed record PluginBuildResult(
    bool Succeeded, string Command, string Output, string ArtifactRef, string? AssemblyArtifactRef = null,
    PluginTestCounts? Tests = null);

/// <summary>
/// Ce que <c>run_unit_tests</c> a réellement exécuté (#67).
///
/// <para>Jusqu'au 03/08/2026 le tool ne rendait qu'un booléen et une queue de log souvent remplie
/// d'avertissements MSBuild : impossible d'y lire le nombre de tests. Or <b>un projet de test vide
/// sort en code 0</b> — un ticket pouvait donc afficher « tests verts » sans qu'aucun test
/// n'existe.</para>
///
/// <para><c>null</c> à la place de ce décompte signifie « illisible », <b>jamais</b> « aucun » :
/// ne pas savoir combien de tests ont tourné n'autorise pas à conclure qu'il n'y en avait pas.</para>
/// </summary>
public sealed record PluginTestCounts(int Total, int Passed, int Failed, int Skipped);

/// <summary>
/// Input of register_step. FilteringAttributes is REQUIRED on Update: without it the plugin
/// fires on every column change (Learn best practice, coded rule — proposition #11).
/// </summary>
public sealed record RegisterStepInput(
    string PluginTypeName,
    string Message,
    string TableLogicalName,
    string Stage = "PostOperation",
    string Mode = "Synchronous",
    IReadOnlyList<string>? FilteringAttributes = null,
    string? StepName = null,
    IReadOnlyList<StepImageInput>? Images = null);

/// <summary>
/// Une image demandée à l'enregistrement d'un step : la photo de la ligne avant ou après
/// l'opération, lue par le plugin sous son alias.
///
/// <para>Sur un <c>Delete</c>, c'est ce qui rend le scénario possible du tout : la ligne n'existe
/// plus au moment où le plugin s'exécute, et sans PreImage il ne peut pas savoir à quel parent elle
/// appartenait.</para>
/// </summary>
public sealed record StepImageInput(
    string Alias,
    string Type = "PreImage",
    IReadOnlyList<string>? Attributes = null);

public sealed record PluginStepResult(
    string StepName,
    Guid StepId,
    string PluginTypeName,
    string Message,
    string TableLogicalName,
    string Stage,
    string Mode,
    IReadOnlyList<string> FilteringAttributes,
    IReadOnlyList<StepImageInput>? Images = null);

/// <summary>Raised when the pipeline refuses an operation (coded rule, nothing written).</summary>
public sealed class PluginPipelineException : InvalidOperationException
{
    public PluginPipelineException(string message) : base(message)
    {
    }
}
