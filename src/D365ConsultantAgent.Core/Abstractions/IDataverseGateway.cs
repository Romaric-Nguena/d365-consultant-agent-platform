namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>Identity of the connected Dataverse environment.</summary>
public sealed record DataverseEnvironmentInfo(
    Guid OrganizationId,
    string FriendlyName,
    string UniqueName,
    string Url,
    string Version,
    Guid CallerId);

/// <summary>A Dataverse solution publisher with its customization prefix.</summary>
public sealed record DataversePublisher(
    Guid Id,
    string UniqueName,
    string FriendlyName,
    string Prefix,
    bool IsDataverseDefault);

/// <summary>Identity and FormXML of a form (F-501).</summary>
/// <param name="SelectedByDefault">
/// Aucun nom n'a été demandé : ce formulaire est le <b>premier</b> principal de la table, pas le
/// seul. Vécu le 25/08/2026 (#146) — sur <c>contoso_expense</c>, qui en porte quatre, le premier est
/// <i>Manager</i> et il rend <c>Libraries: []</c>. Une session en a conclu que le script du ticket
/// 209 n'était câblé sur aucun formulaire ; il l'était sur <i>User</i>. Un inventaire vide sur un
/// formulaire choisi arbitrairement est indiscernable de « aucun script sur cette table » — le motif
/// de #118, une absence rendue comme un fait.
/// </param>
/// <param name="OtherMainForms">
/// Les autres formulaires principaux de la table. La requête les ramène déjà pour choisir le
/// premier : les taire coûtait plus cher que les rendre.
/// </param>
public sealed record DataverseFormInfo(
    Guid Id,
    string Name,
    string TableLogicalName,
    bool IsManaged,
    string FormXml,
    bool SelectedByDefault = false,
    IReadOnlyList<string>? OtherMainForms = null);

/// <summary>
/// Modern command to create (F-503). OnClickEventType: 0 none, 1 Power Fx, 2 JavaScript.
/// Location: 0 Form, 1 Main grid, 2 Sub grid, 3 Associated grid, 4 Quick form.
/// </summary>
public sealed record DataverseCommandSpec(
    string UniqueName,
    string Label,
    string TableLogicalName,
    int Location,
    int OnClickEventType,
    string? JavaScriptWebResourceName,
    string? JavaScriptFunction,
    string? JavaScriptParameters,
    string? Tooltip,
    string? FontIcon,
    decimal? Sequence);

/// <summary>Modifications of an existing modern command (null = untouched).</summary>
/// <param name="JavaScriptParameters">
/// Parametres passes a la fonction, au format <b>tableau JSON</b> — voir
/// <see cref="CommandParameters.PrimaryControl"/>. Ce n'est PAS une liste separee par des virgules,
/// contrairement a ce que la documentation de ce produit a longtemps affirme.
/// Sans eux, une commande moderne appelle la fonction <b>sans aucun argument</b> — le bouton
/// semble alors ne rien faire. Constate le 29/07/2026 sur le bouton Soumettre de T4, trouve par
/// un essai humain et non par l'outil : ils n'etaient modifiables qu'a la creation.
/// </param>
/// <summary>
/// Valeurs de <c>onclickeventjavascriptparameters</c>, etablies par mesure le 29/07/2026.
/// </summary>
/// <remarks>
/// Microsoft decrit cette colonne comme une simple chaine de 4000 caracteres, <b>sans documenter
/// son schema</b>. Il a fallu quatre refus successifs de la plateforme pour apprendre qu'elle
/// attend un tableau JSON d'objets portant un membre <c>type</c> en minuscules, dont la valeur est
/// un entier (<c>0</c> est refuse, <c>1</c> a <c>6</c> sont acceptes) — puis un essai instrumente
/// en conditions reelles pour savoir <b>lequel</b> transmet le contexte de formulaire.
///
/// Sans cette constante, la prochaine personne recommencerait la meme sequence : c'est la
/// connaissance la plus couteuse de la campagne de validation.
/// </remarks>
public static class CommandParameters
{
    /// <summary>
    /// Transmet le contexte de formulaire a la fonction. <b>Sans lui, la fonction est appelee sans
    /// aucun argument</b> et le bouton parait inerte — la panne constatee sur le bouton Soumettre
    /// du ticket 174, trouvee par un essai humain faute d'outil pour relire la configuration.
    /// </summary>
    public const string PrimaryControl = "[{\"type\":5}]";
}

public sealed record DataverseCommandUpdate(
    string? Label = null,
    string? Tooltip = null,
    string? FontIcon = null,
    decimal? Sequence = null,
    bool? Hidden = null,
    string? JavaScriptWebResourceName = null,
    string? JavaScriptFunction = null,
    string? JavaScriptParameters = null);

/// <summary>A modern command as stored in the environment.</summary>
/// <param name="JavaScriptWebResource">Web resource portant la fonction, <c>null</c> si la commande n'execute pas de script.</param>
/// <param name="JavaScriptFunction">Fonction appelee au clic.</param>
/// <param name="JavaScriptParameters">
/// Arguments transmis a la fonction, tels que stockes. <b>Sans eux la fonction est appelee sans
/// aucun argument</b> et le bouton parait inerte — c'est la panne constatee le 29/07/2026 sur le
/// bouton Soumettre de T4, trouvee par un essai humain parce que rien ne permettait de RELIRE
/// cette configuration (proposition #50). Le format exact n'est documente nulle part chez
/// Microsoft : pouvoir relire une commande correctement parametree est le seul moyen fiable de
/// le connaitre.
/// </param>
public sealed record DataverseCommandInfo(
    Guid Id,
    string UniqueName,
    string? Label,
    int Location,
    bool Hidden,
    bool IsManaged,
    string? JavaScriptWebResource = null,
    string? JavaScriptFunction = null,
    string? JavaScriptParameters = null,
    /// <summary>Null = aucune icône posée, la plateforme affiche sa pièce de puzzle générique.</summary>
    string? FontIcon = null);

/// <summary>Plugin assembly to register, with the types it exposes (F-502).</summary>
public sealed record DataversePluginAssemblySpec(
    string Name,
    byte[] Content,
    string Version,
    IReadOnlyList<string> PluginTypeNames);

/// <summary>Ids created (or reused) by the assembly registration.</summary>
public sealed record DataversePluginAssemblyResult(Guid AssemblyId, IReadOnlyDictionary<string, Guid> PluginTypeIds);

/// <summary>
/// Un **plugin package** : l'assembly du plugin et ses dépendances dans un paquet NuGet. C'est le
/// seul mécanisme supporté par Microsoft pour livrer un plugin qui dépend d'une bibliothèque —
/// ILMerge ne l'est pas. Dataverse extrait le paquet et crée lui-même l'assembly et ses types.
/// </summary>
public sealed record DataversePluginPackageSpec(
    string UniqueName,
    byte[] Content,
    string Version,
    IReadOnlyList<string> PluginTypeNames);

/// <summary>Résultat de l'écriture d'un plugin package : le paquet, et les types résolus après extraction.</summary>
public sealed record DataversePluginPackageResult(
    Guid PackageId,
    Guid AssemblyId,
    IReadOnlyDictionary<string, Guid> PluginTypeIds);

/// <summary>
/// Plugin step registration spec (F-502). Stage: 10 PreValidation, 20 PreOperation,
/// 40 PostOperation. Mode: 0 synchronous, 1 asynchronous.
/// </summary>
public sealed record DataversePluginStepSpec(
    string StepName,
    string PluginTypeName,
    string Message,
    string TableLogicalName,
    int Stage,
    int Mode,
    IReadOnlyList<string> FilteringAttributes,
    IReadOnlyList<DataversePluginStepImage>? Images = null);

/// <summary>
/// Une image d'étape : la photo de la ligne <b>avant</b> (PreImage) ou <b>après</b> (PostImage)
/// l'opération, que le plugin lit sous son alias.
///
/// <para><b>Pourquoi cela compte, et pas seulement pour le confort.</b> Sur un <c>Delete</c> en
/// PostOperation, la ligne n'existe plus : sans PreImage, le plugin ne peut pas savoir à quel
/// parent elle appartenait, et un recalcul déclenché par la suppression est tout simplement
/// impossible. Ce n'est pas une optimisation, c'est ce qui rend le scénario réalisable.</para>
///
/// <para><see cref="Attributes"/> vide signifie « toutes les colonnes ». On préfère nommer :
/// une image large recopie toute la ligne à chaque appel, sur chaque enregistrement touché.</para>
/// </summary>
/// <param name="Alias">
/// Le nom sous lequel le code la lit (<c>context.PreEntityImages["…"]</c>). C'est un contrat entre
/// l'enregistrement et le code : le changer casse le plugin sans rien casser à l'enregistrement.
/// </param>
public sealed record DataversePluginStepImage(
    string Alias,
    bool IsPreImage,
    IReadOnlyList<string> Attributes);

/// <summary>Publisher creation spec (F-401 onboarding). OptionValuePrefix: 10000-99999.</summary>
public sealed record DataversePublisherSpec(
    string UniqueName,
    string FriendlyName,
    string Prefix,
    int OptionValuePrefix);

/// <summary>Raised when the Dataverse environment is unreachable, misconfigured or refuses the credentials.</summary>
public sealed class DataverseGatewayException : InvalidOperationException
{
    public DataverseGatewayException(string message, Exception? inner = null)
        : base(message, inner)
    {
    }
}

/// <summary>Specification of an unmanaged solution to create (FIX container, cadrage §8.1).</summary>
public sealed record DataverseSolutionSpec(
    string UniqueName,
    string FriendlyName,
    Guid PublisherId,
    string Description,
    string Version);

/// <summary>
/// Single entry point to Dataverse (CONVENTIONS §Architecture): every Dataverse access goes
/// through this interface, mocked in unit tests, implemented on ServiceClient.
/// </summary>
public interface IDataverseGateway
{
    Task<DataverseEnvironmentInfo> GetEnvironmentInfoAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken cancellationToken = default);

    /// <summary>Creates an unmanaged solution and returns its id.</summary>
    Task<Guid> CreateSolutionAsync(DataverseSolutionSpec spec, CancellationToken cancellationToken = default);

    /// <summary>
    /// Adds one component to a solution. Segmentation flags are set by the caller —
    /// D365ConsultantAgent always adds without subcomponents and without automatic required components (I4).
    /// </summary>
    Task AddSolutionComponentAsync(
        string solutionUniqueName,
        int componentType,
        Guid componentId,
        bool addRequiredComponents,
        bool doNotIncludeSubcomponents,
        CancellationToken cancellationToken = default);

    /// <summary>Removes one component from a solution (the container reference, never the component itself).</summary>
    Task RemoveSolutionComponentAsync(
        string solutionUniqueName,
        int componentType,
        Guid componentId,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the components of a solution with their root component behavior.</summary>
    Task<IReadOnlyList<SolutionComponentInfo>> GetSolutionComponentsAsync(
        string solutionUniqueName,
        CancellationToken cancellationToken = default);

    /// <summary>Detects dependencies required by the solution content but missing from it (pre-export check).</summary>
    Task<IReadOnlyList<DataverseDependency>> RetrieveMissingDependenciesAsync(
        string solutionUniqueName,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the publisher of a solution (prefix source for schema name validation).</summary>
    Task<DataversePublisher> GetSolutionPublisherAsync(string solutionUniqueName, CancellationToken cancellationToken = default);

    /// <summary>Creates a custom table with its primary name column. Returns metadata ids and the logical name.</summary>
    Task<DataverseTableCreation> CreateTableAsync(DataverseTableSpec spec, CancellationToken cancellationToken = default);

    /// <summary>Creates a column on a table. Returns the attribute metadata id.</summary>
    Task<Guid> CreateColumnAsync(DataverseColumnSpec spec, CancellationToken cancellationToken = default);

    /// <summary>Creates a 1:N relationship with its lookup column. Returns relationship and lookup metadata ids.</summary>
    Task<DataverseRelationshipCreation> CreateOneToManyRelationshipAsync(DataverseRelationshipSpec spec, CancellationToken cancellationToken = default);

    /// <summary>Creates a global option set. Returns its metadata id.</summary>
    Task<Guid> CreateGlobalOptionSetAsync(DataverseOptionSetSpec spec, CancellationToken cancellationToken = default);

    /// <summary>Updates table labels/description (null = untouched). Refuses managed tables. Returns the entity metadata id.</summary>
    Task<Guid> UpdateTableAsync(DataverseTableUpdateSpec spec, CancellationToken cancellationToken = default);

    /// <summary>Updates column label/description/required/max length (null = untouched). Refuses managed columns. Returns the attribute metadata id.</summary>
    Task<Guid> UpdateColumnAsync(DataverseColumnUpdateSpec spec, CancellationToken cancellationToken = default);

    /// <summary>Adds options and/or relabels one option of a global option set. Refuses managed option sets. Returns the option set metadata id.</summary>
    Task<Guid> UpdateGlobalOptionSetAsync(DataverseOptionSetUpdateSpec spec, CancellationToken cancellationToken = default);

    /// <summary>Returns table info needed for view construction: object type code, primary id and attribute names.</summary>
    Task<DataverseTableInfo> GetTableInfoAsync(string tableLogicalName, CancellationToken cancellationToken = default);

    /// <summary>Creates a public view (savedquery). Returns its id.</summary>
    Task<Guid> CreateViewAsync(DataverseViewSpec spec, CancellationToken cancellationToken = default);

    /// <summary>Returns a view's identity (name, table, managed state).</summary>
    Task<DataverseViewInfo> GetViewAsync(Guid viewId, CancellationToken cancellationToken = default);

    /// <summary>Updates a view's fetchxml/layoutxml. Refuses managed views.</summary>
    Task UpdateViewAsync(Guid viewId, string fetchXml, string layoutXml, CancellationToken cancellationToken = default);

    /// <summary>Scoped publish of one table (views and metadata become visible in apps).</summary>
    Task PublishTableAsync(string tableLogicalName, CancellationToken cancellationToken = default);

    /// <summary>Finds a web resource by name. Returns null when absent.</summary>
    /// <param name="includeContent">
    /// Reads the published JavaScript as well. Off by default: the publish path only needs the id,
    /// and a script is far larger than the three columns around it.
    /// </param>
    Task<DataverseWebResourceInfo?> GetWebResourceAsync(
        string name, bool includeContent = false, CancellationToken cancellationToken = default);

    /// <summary>Creates or updates a JavaScript web resource. Returns its id and whether it was created.</summary>
    Task<DataverseWebResourceUpsert> UpsertWebResourceAsync(DataverseWebResourceSpec spec, CancellationToken cancellationToken = default);

    /// <summary>Scoped publish of one web resource.</summary>
    Task PublishWebResourceAsync(Guid webResourceId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cree une application model-driven (`appmodule`) et rend son identifiant (L10a).
    ///
    /// <para>Verifie sur Learn le 16/08/2026 : trois colonnes suffisent — <c>name</c>,
    /// <c>uniquename</c> (lettres et chiffres ASCII, prefixe par l'editeur de la solution a la
    /// creation) et <c>webresourceid</c>, l'icone. La plateforme en fournit une par defaut.</para>
    /// </summary>
    Task<Guid> CreateModelDrivenAppAsync(
        DataverseAppSpec spec, string solutionUniqueName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ajoute des composants a une application (message <c>AddAppComponents</c>) : tables,
    /// formulaires, vues, tableaux de bord, plan de site.
    /// </summary>
    Task AddAppComponentsAsync(
        Guid appId, IReadOnlyList<DataverseComponentRef> components, CancellationToken cancellationToken = default);

    /// <summary>
    /// Valide l'application (<c>ValidateApp</c>) : la plateforme dit ce qui manque pour qu'elle
    /// fonctionne — un plan de site absent, une table sans formulaire ni vue. C'est le seul controle
    /// qui repond « cette app est-elle utilisable ? », et il vaut mieux le poser avant l'utilisateur.
    /// </summary>
    Task<DataverseAppValidation> ValidateAppAsync(Guid appId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Retrouve une application par son nom unique, ou <c>null</c> (L10a, mise a jour).
    ///
    /// <para>La plateforme <b>prefixe</b> le nom unique de l'editeur a la creation : l'app demandee
    /// sous « SuiviDossiers » est stockee « demo_SuiviDossiers ». La recherche accepte donc les deux
    /// formes, sans quoi on ne retrouverait jamais ce qu'on vient de creer.</para>
    /// </summary>
    Task<Guid?> FindAppByUniqueNameAsync(string uniqueName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Resout l'identifiant d'un composant a partir de son NOM (L10a).
    ///
    /// <para><b>Pourquoi c'est indispensable.</b> <c>AddAppComponents</c> exige des identifiants, et
    /// aucun tool n'exposait celui d'une table : l'agent ne pouvait donc pas composer une
    /// application. C'est #52 en miroir — la, des GUID sans noms ; ici, des noms sans GUID. Le
    /// produit doit toujours accepter le nom : c'est ce que l'humain connait, et deviner un GUID est
    /// exactement ce qu'on ne veut pas d'un agent.</para>
    ///
    /// <para>Rend <c>null</c> quand le composant n'existe pas : l'appelant refuse alors en le
    /// nommant, plutot que de laisser la plateforme rendre une erreur sur un identifiant vide.</para>
    /// </summary>
    /// <param name="table">
    /// La table proprietaire, requise pour un formulaire ou une vue : deux tables ont souvent une
    /// vue « Actives », et sans elle on prendrait celle d'une autre.
    /// </param>
    Task<Guid?> ResolveAppComponentIdAsync(
        string componentType, string name, string? table = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// Les applications model-driven de l'environnement (L10a).
    ///
    /// <para>Manquait a la mise a jour : on ne met pas a jour une application qu'on ne sait pas
    /// trouver. Sans elle, la seule facon d'atteindre une app existante etait d'en deviner le nom
    /// unique — et se tromper aurait CREE une application de plus chez le client.</para>
    /// </summary>
    Task<IReadOnlyList<DataverseAppSummary>> ListAppsAsync(
        bool includeManaged = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cette application est-elle <b>geree</b> ? <c>null</c> si elle n'existe pas.
    ///
    /// <para>Une app livree par Microsoft, ou posee par une mise a jour Microsoft, ne se modifie
    /// pas : la prochaine mise a jour ecraserait le travail, et le client se retrouverait avec une
    /// application qui ne ressemble ni a ce que l'editeur livre ni a ce que l'ESN a fait. Seules les
    /// applications **non gerees** — celles du client, ou celles qu'une ESN a deployees dans le cadre
    /// d'un projet ou d'une TMA — sont modifiables.</para>
    /// </summary>
    Task<bool?> IsAppManagedAsync(Guid appId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Les applications <b>canvas</b> de l'environnement (L10b), lues dans la table <c>canvasapp</c>.
    ///
    /// <para><b>Pourquoi par la table et non par <c>pac canvas list</c>.</b> Une app canvas est une
    /// ligne Dataverse : la lire ne demande donc aucun binaire externe, et fonctionne depuis le
    /// serveur heberge — dont le conteneur n'a ni <c>git</c> ni <c>pac</c>. Passer par le CLI aurait
    /// rendu la lecture indisponible la ou elle sert le plus.</para>
    /// </summary>
    Task<IReadOnlyList<DataverseCanvasApp>> ListCanvasAppsAsync(
        bool includeManaged = false, CancellationToken cancellationToken = default);

    /// <summary>
    /// Une application canvas et ses dependances, ou <c>null</c> si elle n'existe pas.
    /// </summary>
    Task<DataverseCanvasApp?> GetCanvasAppAsync(Guid canvasAppId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Les flux cloud modernes de l'environnement (<c>workflow</c>, <c>category</c> = 5, L8/#105).
    ///
    /// <para>Filtre sur <c>type</c> = 1 (Definition) : activer un flux cree une seconde ligne de
    /// type 2 (Activation), et la rendre ferait apparaitre chaque flux actif <b>deux fois</b>.</para>
    /// </summary>
    Task<IReadOnlyList<DataverseFlow>> ListFlowsAsync(
        bool includeManaged = false, CancellationToken cancellationToken = default);

    /// <summary>Un flux et son <c>clientdata</c>, ou <c>null</c> s'il n'existe pas.</summary>
    Task<DataverseFlow?> GetFlowAsync(Guid flowId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Remplace le <c>clientdata</c> d'un flux. Le JSON est <b>construit par le serveur</b> a partir
    /// de l'existant (voir <c>FlowClientData.PatchParameter</c>) : il n'est jamais recu du modele.
    /// </summary>
    Task UpdateFlowClientDataAsync(Guid flowId, string clientData, CancellationToken cancellationToken = default);

    /// <summary>Retire des composants d'une application (<c>RemoveAppComponents</c>).</summary>
    Task RemoveAppComponentsAsync(
        Guid appId, IReadOnlyList<DataverseComponentRef> components, CancellationToken cancellationToken = default);

    /// <summary>Publie l'application (<c>PublishXml</c>, section <c>appmodules</c>).</summary>
    Task PublishAppAsync(Guid appId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Cree le plan de site d'une application et le lui rattache (L10a).
    ///
    /// <para><c>isappaware</c> vaut 1 : c'est ce qui distingue le plan de site <b>d'une
    /// application</b> de celui, unique, de l'organisation. Le confondre reviendrait a reecrire la
    /// navigation de tout l'environnement du client.</para>
    /// </summary>
    Task<DataverseSiteMapUpsert> UpsertAppSiteMapAsync(
        Guid appId, string siteMapXml, string uniqueName, string solutionUniqueName,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Les plans de site rattaches a une application, avec leur XML (#124).
    ///
    /// <para><b>Le manque, constate le 21/08/2026 en deroulant le ticket 204</b> — et c'est l'agent
    /// qui a refuse de s'en passer : <c>set_app_sitemap</c> REMPLACE tout le plan, et rien ne
    /// permettait de lire l'existant. Ecrire sans avoir lu detruisait la navigation du client, alors
    /// que « lis avant d'ecrire » est impose partout ailleurs (<c>get_webresource</c> avant
    /// <c>upsert_webresource</c>, <c>get_form_xml</c> avant <c>patch_form</c>).</para>
    ///
    /// <para><b>La recherche part de l'APPLICATION, pas de notre convention de nommage.</b> Le
    /// nom unique deterministe ne retrouve que les plans que D365ConsultantAgent a lui-meme crees ; celui qu'un
    /// administrateur a fait dans le maker portal porte un autre nom, et resterait invisible. On
    /// interroge donc <c>appmodulecomponent</c> sur le type 62.</para>
    ///
    /// <para>Rend une LISTE : une application n'est censee porter qu'un plan de site, et en trouver
    /// plusieurs est un etat casse qu'il vaut mieux montrer que masquer derriere un « le premier ».</para>
    /// </summary>
    Task<IReadOnlyList<DataverseSiteMap>> GetAppSiteMapsAsync(
        Guid appId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Ce que l'application CONTIENT (<c>RetrieveAppComponents</c>).
    ///
    /// <para>Le manque, constate le 17/08/2026 pendant le premier test reel : on savait creer,
    /// ajouter et retirer, mais pas <b>lire</b>. Apres un retrait, la plateforme avertissait
    /// « App does not reference at least one entity » et rien ne permettait de verifier ce qui
    /// restait. Mettre a jour ce qu'on ne peut pas regarder, c'est travailler a l'aveugle.</para>
    /// </summary>
    Task<IReadOnlyList<DataverseAppComponent>> ListAppComponentsAsync(
        Guid appId, CancellationToken cancellationToken = default);

    /// <summary>Exports an unmanaged solution as a zip archive.</summary>
    Task<byte[]> ExportSolutionAsync(string solutionUniqueName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Traduit des identifiants de composants en NOMS (#52).
    ///
    /// <para><b>Le defaut.</b> Le rapport de dependances rendait des GUID la ou le Solution Checker
    /// rend « schemaName <c>demo_categorycode</c>, displayName Categorie ». Le consultant recevait un
    /// refus et cinq identifiants opaques, sans chemin d'action — et aucun tool ne savait les
    /// traduire. <b>Effet mesure sur l'agent lui-meme</b> le 29/07/2026 : faute de nom, il a
    /// <b>deduit</b> l'identite d'un GUID et l'a annoncee comme une lecture. Un rapport illisible ne
    /// ralentit pas seulement : il fabrique des affirmations non fondees.</para>
    ///
    /// <para>Meilleur effort : un composant qu'on ne sait pas nommer est simplement absent du
    /// dictionnaire. Ne pas savoir lire un nom ne doit jamais faire echouer le controle qui le
    /// demandait.</para>
    /// </summary>
    Task<IReadOnlyDictionary<Guid, DataverseComponentName>> ResolveComponentNamesAsync(
        IReadOnlyList<DataverseComponentRef> components, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, DataverseComponentName>>(
            new Dictionary<Guid, DataverseComponentName>());

    /// <summary>
    /// Deletes an UNMANAGED solution container — its components survive (platform behavior).
    /// Managed or missing solutions are refused with an explicit error (F-302 closure only).
    /// </summary>
    Task DeleteSolutionAsync(string solutionUniqueName, CancellationToken cancellationToken = default);

    /// <summary>Creates a Dataverse publisher (console onboarding, F-401 — never exposed as an agent tool).</summary>
    Task<Guid> CreatePublisherAsync(DataversePublisherSpec spec, CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns a main form of the table (F-501). When formName is null the first main form
    /// (type 2) is returned; the FormXML comes back as published.
    /// </summary>
    Task<DataverseFormInfo> GetFormAsync(string tableLogicalName, string? formName = null, CancellationToken cancellationToken = default);

    /// <summary>Writes the patched FormXML back on the systemform (F-501).</summary>
    Task UpdateFormXmlAsync(Guid formId, string formXml, CancellationToken cancellationToken = default);

    /// <summary>
    /// Registers (or updates) an SDK message processing step for a deployed plugin type
    /// (F-502). Returns the step id; the caller adds it to the run's FIX.
    /// </summary>
    Task<Guid> RegisterPluginStepAsync(DataversePluginStepSpec spec, CancellationToken cancellationToken = default);

    /// <summary>Finds a plugin step by name (F-706); returns its id, or <c>null</c> if none exists.</summary>
    Task<Guid?> FindPluginStepAsync(string stepName, CancellationToken cancellationToken = default);

    /// <summary>Enables or disables a plugin step by id (F-706), via its state — reversible.</summary>
    Task SetPluginStepStateAsync(Guid stepId, bool disabled, CancellationToken cancellationToken = default);

    /// <summary>Deletes a plugin step by id (F-706).</summary>
    Task DeletePluginStepAsync(Guid stepId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the plugin assemblies of the environment with their types and registered steps.
    ///
    /// <para>Plugins were the only area with no read tool: an agent asked to change an existing
    /// plugin could register and disable steps but never see what was already in place, so it
    /// worked blind. Modifying an Update step in particular requires knowing its current filtering
    /// attributes.</para>
    ///
    /// <para>Managed assemblies are excluded unless <paramref name="includeManaged"/> is set: an
    /// environment carries hundreds of Microsoft steps, and drowning the client's own plugins in
    /// them would make the answer useless.</para>
    /// </summary>
    Task<IReadOnlyList<DataversePluginRegistration>> ListPluginRegistrationsAsync(
        string? assemblyName = null,
        string? tableLogicalName = null,
        bool includeManaged = false,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Lit le journal de trace des plugins de l'environnement (<c>plugintracelog</c>) — F-708.
    ///
    /// <para><b>Pourquoi ce trou comptait.</b> L'agent savait lire l'<i>enregistrement</i> d'un
    /// plugin et son <i>code</i>, jamais son <i>exécution</i>. Or la cause première d'une anomalie —
    /// la pile d'exception, les traces que le plugin écrit lui-même — ne vit que là. Sans ce tool,
    /// diagnostiquer revient à demander au consultant de coller l'erreur, donc à dépendre de ce
    /// qu'il a bien voulu recopier.</para>
    ///
    /// <para><b>Le réglage voyage avec la réponse, et c'est le cœur du contrat.</b> La journalisation
    /// de trace est <b>éteinte par défaut</b> dans Dataverse. Rendre une liste vide laisserait donc
    /// conclure « le plugin n'a pas échoué » alors que la question n'a jamais été posée — la forme
    /// d'erreur la plus chère de ce produit (cf. #51, #55, #56 : un contrôle qui passe sur du vide).
    /// L'appelant reçoit toujours <see cref="DataversePluginTraceReport.Setting"/>, et un
    /// <see cref="DataversePluginTraceReport.Diagnostic"/> dès que le résultat peut tromper.</para>
    /// </summary>
    Task<DataversePluginTraceReport> ReadPluginTracesAsync(
        PluginTraceQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>Lists the modern commands (appaction) of a table, optionally by location (F-503).</summary>
    Task<IReadOnlyList<DataverseCommandInfo>> ListCommandsAsync(
        string tableLogicalName, int? location = null, CancellationToken cancellationToken = default);

    /// <summary>Creates a modern command (appaction) and returns its id (F-503).</summary>
    /// <param name="solutionUniqueName">
    /// FIX qui doit porter la commande. Passe a la plateforme <b>dans la requete de creation</b>,
    /// pas par un ajout separe : creer puis rattacher laissait une fenetre ou l'echec du second
    /// geste abandonnait une personnalisation qu'aucune solution ne possede (constate le
    /// 29/07/2026, proposition #49). Ici l'operation est atomique — et la plateforme choisit
    /// elle-meme le type de composant, donc plus aucun code numerique a tenir a jour.
    /// </param>
    Task<Guid> CreateCommandAsync(DataverseCommandSpec spec, string solutionUniqueName, CancellationToken cancellationToken = default);

    /// <summary>Updates an existing modern command; null fields are left untouched (F-503).</summary>
    /// <param name="solutionUniqueName">FIX qui doit porter la commande — meme raison qu'a la creation.</param>
    Task UpdateCommandAsync(Guid commandId, DataverseCommandUpdate update, string solutionUniqueName, CancellationToken cancellationToken = default);

    /// <summary>
    /// Registers (or updates) a plugin assembly and its plugin types (F-502) — what the
    /// Plugin Registration Tool does, driven by the SDK so it stays scriptable. Sandbox
    /// isolation and database source type, as required for online environments.
    /// </summary>
    Task<DataversePluginAssemblyResult> RegisterPluginAssemblyAsync(
        DataversePluginAssemblySpec spec, CancellationToken cancellationToken = default);

    /// <summary>
    /// Écrit (ou met à jour) un **plugin package** et résout les types que Dataverse en a extraits.
    /// Voie obligatoire dès qu'un plugin a une dépendance : l'enregistrement d'assembly seul ne peut
    /// pas les embarquer, et ILMerge n'est pas supporté.
    /// </summary>
    Task<DataversePluginPackageResult> RegisterPluginPackageAsync(
        DataversePluginPackageSpec spec, CancellationToken cancellationToken = default);

    /// <summary>Resolves a table's logical name from its metadata id (solution component inspection).</summary>
    Task<string> GetTableLogicalNameByMetadataIdAsync(Guid metadataId, CancellationToken cancellationToken = default);

    /// <summary>Identifiant de metadonnees d'une table existante, depuis son nom logique.</summary>
    /// <remarks>
    /// Necessaire pour rattacher a la FIX une table qu'on ne cree pas — le cas d'un bouton de barre
    /// de commandes, qui modifie la barre d'une table existante. Sans ce rattachement la table n'est
    /// jamais publiee, et la modification n'atteint pas le client (proposition #51).
    /// </remarks>
    Task<Guid> GetTableMetadataIdAsync(string tableLogicalName, CancellationToken cancellationToken = default);

    /// <summary>Retrieves every table with its columns (metadata snapshot, F-201).</summary>
    Task<IReadOnlyList<MetadataTableSnapshot>> RetrieveAllTablesAsync(CancellationToken cancellationToken = default);

    /// <summary>Lists every solution of the environment.</summary>
    Task<IReadOnlyList<MetadataSolutionSnapshot>> ListSolutionsSnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>Lists every form (systemform) with its FormXML.</summary>
    Task<IReadOnlyList<MetadataFormSnapshot>> ListFormsSnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>Lists every view (savedquery) with its FetchXML.</summary>
    Task<IReadOnlyList<MetadataViewSnapshot>> ListViewsSnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>Lists every visible plugin step.</summary>
    Task<IReadOnlyList<MetadataPluginStepSnapshot>> ListPluginStepsSnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>Lists every modern flow (workflow category 5), without its definition payload.</summary>
    Task<IReadOnlyList<MetadataFlowSnapshot>> ListFlowsSnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists every business rule (workflow category 2) <b>with its logic</b>.
    /// </summary>
    /// <remarks>
    /// Same table as the flows, deliberately a separate call and a separate indexed type: the whole
    /// point of indexing them is that an agent can conclude « the cause is a business rule » rather
    /// than « something in workflow ». A rule that hides or locks a column is the most common cause
    /// of the « the field is empty and it should not be » ticket.
    /// </remarks>
    Task<IReadOnlyList<MetadataBusinessRuleSnapshot>> ListBusinessRulesSnapshotAsync(CancellationToken cancellationToken = default);
}

/// <summary>Normalized column descriptor (metadata snapshot).</summary>
public sealed record MetadataColumnSnapshot(
    string LogicalName,
    string Type,
    string? DisplayName,
    bool IsCustom,
    string RequiredLevel);

/// <summary>Normalized table descriptor (metadata snapshot).</summary>
public sealed record MetadataTableSnapshot(
    string LogicalName,
    string? DisplayName,
    string? Description,
    bool IsCustom,
    bool IsManaged,
    IReadOnlyList<MetadataColumnSnapshot> Columns);

/// <summary>Normalized solution descriptor (metadata snapshot).</summary>
public sealed record MetadataSolutionSnapshot(
    string UniqueName,
    string? FriendlyName,
    string? Version,
    bool IsManaged,
    string? PublisherUniqueName);

/// <summary>Normalized form descriptor (metadata snapshot).</summary>
public sealed record MetadataFormSnapshot(
    Guid Id,
    string Name,
    string TableLogicalName,
    int FormType,
    bool IsManaged,
    string? FormXml);

/// <summary>Normalized view descriptor (metadata snapshot).</summary>
/// <param name="IsDefault">
/// La vue par défaut — <b>pour son <paramref name="QueryType"/></b>, et la nuance compte : une vue
/// de recherche avancée peut porter ce drapeau sans être ce qu'un utilisateur voit en ouvrant la
/// table. « La vue par défaut » au sens courant, c'est <c>IsDefault</c> ET <c>QueryType = "main"</c>.
/// </param>
/// <param name="QueryType">
/// À quoi sert la vue : <c>main</c> (ce que l'utilisateur choisit dans le sélecteur), <c>lookup</c>,
/// <c>quick-find</c>… Le code brut est rendu tel quel quand il n'est pas connu — inventer un nom
/// serait pire que montrer un nombre.
/// </param>
public sealed record MetadataViewSnapshot(
    Guid Id,
    string Name,
    string TableLogicalName,
    bool IsManaged,
    string? FetchXml,
    bool IsDefault = false,
    string? QueryType = null);

/// <summary>Normalized plugin step descriptor (metadata snapshot).</summary>
public sealed record MetadataPluginStepSnapshot(
    Guid Id,
    string Name,
    string? Message,
    string? TableLogicalName,
    int Stage,
    int Mode,
    string? Handler);

/// <summary>Normalized modern flow descriptor (metadata snapshot).</summary>
/// <param name="Definition">
/// The flow's own definition (trigger, actions, referenced columns), so that « which flow touches
/// this column » is answerable. Capped — see <paramref name="DefinitionTruncated"/>.
/// </param>
/// <param name="DefinitionTruncated">
/// <c>true</c> when the definition was too large to keep whole. It matters far beyond tidiness: on a
/// truncated flow, <b>not finding</b> a column proves nothing. Silently truncating would let an
/// agent conclude « this flow does not touch that column » when it does.
/// </param>
public sealed record MetadataFlowSnapshot(
    Guid Id,
    string Name,
    string? PrimaryTable,
    string State,
    string? Definition = null,
    bool DefinitionTruncated = false);

/// <summary>Normalized business rule descriptor (metadata snapshot).</summary>
/// <param name="Scope">
/// Documented <c>workflow_scope</c> values: user, businessunit, parentchildbusinessunit,
/// organization. This is <b>not</b> the entity-versus-form distinction — see <paramref name="FormId"/>.
/// </param>
/// <param name="FormId">
/// <c>null</c> when the rule applies to the whole table; set when it is bound to one form.
/// <b>This</b> is the distinction that matters when diagnosing: a column filled in a view but empty
/// on one screen can only come from a rule bound to that form, never from a table-wide one.
/// </param>
/// <param name="Logic">
/// The rule's own definition, kept as-is. It is what makes « which business rules touch this
/// column » answerable: the knowledge base indexes the payload full-text, so a rule that references
/// demo_categorycode is found by searching that name. Null when the rule carries no readable
/// definition.
/// </param>
public sealed record MetadataBusinessRuleSnapshot(
    Guid Id,
    string Name,
    string? PrimaryTable,
    string State,
    string Scope,
    Guid? FormId,
    string? Logic,
    bool LogicTruncated = false);

/// <summary>Identity of an existing web resource.</summary>
/// <summary>
/// A web resource and, when asked for, its <b>published content</b>. <see cref="JavaScript"/> is
/// null when the content was not requested — never confuse « not read » with « empty ».
///
/// <para>Le contenu manquait jusqu'au 30/07/2026 : le <c>ColumnSet</c> ne demandait pas la colonne
/// <c>content</c>. Un ticket comme T4b — « faire évoluer une web resource existante » — obligeait
/// donc à réécrire à l'aveugle, ce qui en TMA réelle détruit toute modification faite hors
/// D365ConsultantAgent (proposition #50b).</para>
/// </summary>
public sealed record DataverseWebResourceInfo(Guid Id, string Name, bool IsManaged, string? JavaScript = null);

/// <summary>JavaScript web resource spec (content as plain text, encoded by the gateway).</summary>
public sealed record DataverseWebResourceSpec(
    string Name,
    string? DisplayName,
    string? Description,
    string JavaScript);

/// <summary>Result of a web resource upsert.</summary>
public sealed record DataverseWebResourceUpsert(Guid Id, bool Created);

/// <summary>Table info for view construction.</summary>
public sealed record DataverseTableInfo(
    string LogicalName,
    int ObjectTypeCode,
    string PrimaryIdAttribute,
    IReadOnlyList<string> AttributeNames);

/// <summary>View (savedquery) creation spec — FetchXml pre-validated, LayoutXml server-built.</summary>
public sealed record DataverseViewSpec(
    string TableLogicalName,
    string Name,
    string? Description,
    string FetchXml,
    string LayoutXml);

/// <summary>Identity of an existing view.</summary>
/// <param name="FetchXml">
/// Le FetchXML **tel qu'il est en base** (#128). Sans lui, `update_view_fetchxml` — qui REMPLACE
/// tout — n'avait aucune lecture en face, et la seule copie disponible venait de l'index de
/// métadonnées : périmé, elle fait silencieusement revenir en arrière une modification faite depuis.
/// Même forme que `get_form_xml` devant `patch_form`, ou `get_webresource` devant `upsert`.
/// </param>
/// <param name="LayoutXml">La disposition des colonnes, qui accompagne le FetchXML dans l'écriture.</param>
public sealed record DataverseViewInfo(
    Guid Id,
    string Name,
    string TableLogicalName,
    bool IsManaged,
    string? FetchXml = null,
    string? LayoutXml = null);

/// <summary>Table update spec (null = untouched).</summary>
public sealed record DataverseTableUpdateSpec(
    string TableLogicalName,
    string? DisplayName,
    string? PluralDisplayName,
    string? Description);

/// <summary>Column update spec (null = untouched). MaxLength only applies to text/multiline columns.</summary>
public sealed record DataverseColumnUpdateSpec(
    string TableLogicalName,
    string ColumnLogicalName,
    string? DisplayName,
    string? Description,
    int? MaxLength);

/// <summary>Global option set update spec: options to add, and at most one relabel (by value).</summary>
public sealed record DataverseOptionSetUpdateSpec(
    string Name,
    IReadOnlyList<string> AddOptions,
    int? RelabelValue,
    string? RelabelLabel);

/// <summary>Table creation spec (metadata). Ownership is one of <see cref="SchemaTableOwnership.Supported"/>.</summary>
public sealed record DataverseTableSpec(
    string SchemaName,
    string DisplayName,
    string PluralDisplayName,
    string? Description,
    string PrimaryNameSchemaName,
    string PrimaryNameDisplayName,
    string Ownership);

/// <summary>Result of a table creation.</summary>
public sealed record DataverseTableCreation(Guid EntityMetadataId, Guid PrimaryAttributeMetadataId, string LogicalName);

/// <summary>Column creation spec. Type is one of <see cref="SchemaColumnTypes.Supported"/>.</summary>
public sealed record DataverseColumnSpec(
    string TableLogicalName,
    string SchemaName,
    string DisplayName,
    string Type,
    string? Description,
    bool Required,
    int? MaxLength,
    string? GlobalOptionSetName);

/// <summary>1:N relationship creation spec (lookup on the referencing/many side).</summary>
public sealed record DataverseRelationshipSpec(
    string SchemaName,
    string ReferencedTable,
    string ReferencingTable,
    string LookupSchemaName,
    string LookupDisplayName);

/// <summary>Result of a relationship creation.</summary>
public sealed record DataverseRelationshipCreation(Guid RelationshipMetadataId, Guid LookupAttributeMetadataId);

/// <summary>Global option set creation spec (option values assigned by the platform).</summary>
public sealed record DataverseOptionSetSpec(string Name, string DisplayName, IReadOnlyList<string> Options);

/// <summary>A component row of a solution. RootComponentBehavior: 0 = include subcomponents (full), 1 = do not include, 2 = shell only.</summary>
public sealed record SolutionComponentInfo(Guid ObjectId, int ComponentType, int? RootComponentBehavior);

/// <summary>
/// A raw Dataverse dependency (component type codes as returned by the platform).
///
/// <para><paramref name="RequiredComponentSolution"/> and <paramref name="RequiredComponentIsManaged"/>
/// describe the solution that **owns** the required component. They are what tells a genuine gap apart
/// from a false alarm: a component owned by a *managed* solution (Microsoft out-of-the-box content, or
/// an ISV solution) is present in every target environment that has that solution installed, so it must
/// **not** be shipped inside a client FIX. Only components owned by an *unmanaged* solution — the
/// client's own customisations — are really missing.</para>
///
/// <para>Both default to "unknown" (no solution, unmanaged): a gate must fail safe, so a dependency we
/// could not attribute stays blocking.</para>
/// </summary>
public sealed record DataverseDependency(
    int RequiredComponentType,
    Guid RequiredComponentId,
    int DependentComponentType,
    Guid DependentComponentId,
    string? RequiredComponentSolution = null,
    bool RequiredComponentIsManaged = false);

/// <summary>A plugin assembly of the environment, with the types and steps it carries.</summary>
public sealed record DataversePluginRegistration(
    Guid AssemblyId,
    string AssemblyName,
    string? Version,
    bool IsManaged,
    IReadOnlyList<DataversePluginTypeInfo> Types);

/// <summary>A plugin type (the class) and the steps registered on it.</summary>
public sealed record DataversePluginTypeInfo(
    Guid TypeId,
    string TypeName,
    IReadOnlyList<DataversePluginStepInfo> Steps);

/// <summary>
/// A registered SDK message processing step. <paramref name="FilteringAttributes"/> is what an agent
/// needs before touching an Update step — registering one without them is refused (coded rule), so
/// not being able to read them made an existing step impossible to modify safely.
/// </summary>
public sealed record DataversePluginStepInfo(
    Guid StepId,
    string Name,
    string? Message,
    string? TableLogicalName,
    int Stage,
    int Mode,
    bool Disabled,
    string? FilteringAttributes,
    IReadOnlyList<DataverseStepImageInfo>? Images = null);

/// <summary>
/// Une image attachée à un step, telle qu'elle existe dans l'environnement.
///
/// <para>Lisible, et pas seulement écrivable : sans cela, la seule preuve qu'une image existe est
/// la réponse de l'écriture qui l'a créée — une affirmation, pas une mesure. Et un consultant qui
/// reprend un plugin existant a besoin de voir ce que ses images portent avant d'y toucher, comme
/// pour les colonnes de filtrage d'un step Update.</para>
/// </summary>
public sealed record DataverseStepImageInfo(string Alias, bool IsPreImage, string? Attributes);

/// <summary>Ce qu'on demande au journal de trace (F-708).</summary>
/// <param name="OnlyErrors">
/// Vrai par défaut : sur un environnement réglé sur « All », chaque exécution laisse une trace, et
/// la question posée est presque toujours « qu'est-ce qui a échoué ». Le tout reste accessible.
/// </param>
/// <param name="SinceMinutes">
/// Fenêtre de temps. Dataverse purge ces traces au bout de <b>24 h</b> : demander au-delà n'est pas
/// une erreur, mais l'appelant doit savoir que le silence peut venir de la purge.
/// </param>
public sealed record PluginTraceQuery(
    string? TypeName = null,
    string? MessageName = null,
    string? TableLogicalName = null,
    Guid? CorrelationId = null,
    bool OnlyErrors = true,
    int SinceMinutes = 60,
    int MaxResults = 20);

/// <summary>Réglage de journalisation de trace de l'environnement (<c>plugintracelogsetting</c>).</summary>
public enum PluginTraceSetting
{
    /// <summary>Le réglage n'a pas pu être lu — dit tel quel plutôt que supposé éteint ou allumé.</summary>
    Unknown = -1,

    /// <summary>Éteint. C'est le défaut Dataverse : aucune trace n'est écrite, par personne.</summary>
    Off = 0,

    /// <summary>Exceptions seules.</summary>
    ExceptionsOnly = 1,

    /// <summary>Tout : chaque exécution laisse une trace.</summary>
    All = 2,
}

/// <summary>
/// Ce que rend une lecture de traces : les traces, <b>le réglage en vigueur</b>, et un diagnostic
/// quand la liste seule induirait en erreur.
/// </summary>
/// <param name="Diagnostic">
/// Phrase destinée à l'agent, renseignée uniquement quand elle change la lecture du résultat :
/// trace éteinte, mode « exceptions seules » alors qu'on demandait tout, fenêtre au-delà de la
/// rétention. <c>null</c> quand la liste se suffit à elle-même.
/// </param>
public sealed record DataversePluginTraceReport(
    PluginTraceSetting Setting,
    IReadOnlyList<DataversePluginTrace> Traces,
    string? Diagnostic = null);

/// <summary>
/// Une trace d'exécution de plugin.
/// </summary>
/// <param name="Truncated">
/// Vrai quand <paramref name="MessageBlock"/> ou <paramref name="ExceptionDetails"/> a été coupé.
/// Le drapeau voyage avec la donnée : couper en silence laisserait conclure « le plugin ne touche
/// pas cette colonne » sur une trace amputée (même leçon que la proposition #44).
/// </param>
public sealed record DataversePluginTrace(
    Guid TraceId,
    DateTime CreatedOnUtc,
    string TypeName,
    string? MessageName,
    string? TableLogicalName,
    int Depth,
    string? Mode,
    int DurationMs,
    bool HasException,
    string? ExceptionDetails,
    string? MessageBlock,
    bool Truncated = false,
    Guid? CorrelationId = null);

/// <summary>Un composant a nommer : son type semantique (table, column, form...) et son id.</summary>
public sealed record DataverseComponentRef(string ComponentType, Guid ComponentId);

/// <summary>
/// Le nom d'un composant. <paramref name="LogicalName"/> est celui qu'on ecrit dans du code ou une
/// requete ; <paramref name="DisplayName"/> est celui que le metier reconnait. Les deux servent :
/// le premier pour agir, le second pour comprendre de quoi on parle.
/// </summary>
public sealed record DataverseComponentName(string LogicalName, string? DisplayName = null);

/// <summary>Une application model-driven a creer.</summary>
/// <param name="UniqueName">
/// Lettres et chiffres ASCII uniquement : la plateforme le prefixe de l'editeur de la solution. Un
/// nom unique refuse apres coup invaliderait un plan deja approuve, d'ou la validation en amont.
/// </param>
/// <param name="WebResourceId">
/// L'icone. <c>null</c> = celle fournie par la plateforme
/// (<c>953b9fac-1e5e-e611-80d6-00155ded156f</c>, documentee sur Learn).
/// </param>
/// <remarks>
/// L'application rejoint sa solution par le parametre <c>SolutionUniqueName</c> de la requete de
/// creation, jamais par un <c>AddSolutionComponent</c> avec un code de type ecrit a la main :
/// verifie le 16/08/2026, la liste officielle des <c>componenttype</c> ne contient <b>aucune</b>
/// entree AppModule, et la documentation previent que « certains types recents n'y figurent pas ».
/// C'est exactement le piege deja paye sur les commandes (10355, interprete comme
/// <c>appactionmigration</c>). Laisser la plateforme determiner le type, c'est ne plus pouvoir se
/// tromper.
/// </remarks>
public sealed record DataverseAppSpec(
    string Name, string UniqueName, string? Description = null, Guid? WebResourceId = null);

/// <summary>Ce que la plateforme reproche a une application, ou rien.</summary>
public sealed record DataverseAppValidation(bool Success, IReadOnlyList<DataverseAppValidationIssue> Issues);

/// <param name="Severity">« Error » ou « Warning » : un avertissement n'empeche pas de livrer.</param>
public sealed record DataverseAppValidationIssue(string Severity, string Message);

/// <summary>Le plan de site apres upsert : son identifiant, et s'il vient d'etre cree.</summary>
/// <param name="Created">
/// <c>false</c> = le plan existant a ete mis a jour. Le dire evite d'annoncer « cree » sur une mise
/// a jour, ce qui laisserait croire qu'un second plan a ete ajoute.
/// </param>
public sealed record DataverseSiteMapUpsert(Guid SiteMapId, bool Created);

/// <summary>Un plan de site tel qu'il est range : son identite, son nom unique, et son XML (#124).</summary>
public sealed record DataverseSiteMap(Guid SiteMapId, string? UniqueName, string Xml);

/// <summary>Un composant present dans une application.</summary>
public sealed record DataverseAppComponent(string ComponentType, Guid ComponentId, string? Name = null);

/// <summary>Une application model-driven de l'environnement.</summary>
/// <param name="IsManaged">
/// Geree = fournie par Microsoft ou un editeur tiers. On ne la modifie pas ; la lire reste utile.
/// </param>
public sealed record DataverseAppSummary(Guid AppId, string Name, string UniqueName, bool IsManaged);

/// <summary>
/// Un flux, tel que la table <c>workflow</c> le porte.
/// </summary>
/// <param name="State">Draft, Activated ou Suspended — « Draft » veut dire que le flux est ETEINT.</param>
/// <param name="ClientDataJson">
/// La definition. Non demandee par la liste : la colonne monte a 1 073 741 823 caracteres.
/// </param>
public sealed record DataverseFlow(
    Guid FlowId,
    string Name,
    string? Description,
    string Category,
    string State,
    bool IsManaged,
    string? Owner,
    DateTime? CreatedOn,
    DateTime? ModifiedOn,
    string? ClientDataJson = null);

/// <summary>
/// Une application canvas, telle que la table <c>canvasapp</c> la porte.
/// </summary>
/// <param name="Name">
/// Nom UNIQUE (colonne <c>name</c>, attribut primaire) — souvent un GUID pour une app canvas, ce qui
/// est precisement pourquoi <c>DisplayName</c> existe et pourquoi on rend les deux.
/// </param>
/// <param name="ConnectionReferencesJson">
/// JSON brut des connecteurs. Non demande par la liste : la colonne va jusqu'a 768 000 caracteres, et
/// la ramener pour chaque app noierait la reponse.
/// </param>
public sealed record DataverseCanvasApp(
    Guid CanvasAppId,
    string Name,
    string DisplayName,
    string? Description,
    bool IsManaged,
    string Type,
    string? Status,
    string? AppVersion,
    DateTime? CreatedTime,
    DateTime? LastModifiedTime,
    DateTime? LastPublishTime,
    string? Owner = null,
    string? ConnectionReferencesJson = null,
    string? DatabaseReferencesJson = null);
