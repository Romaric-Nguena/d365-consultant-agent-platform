using System.ComponentModel;
using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

/// <summary>Une application canvas de l'environnement, telle qu'on la retrouve.</summary>
public sealed record CanvasAppView(
    Guid CanvasAppId, string Name, string DisplayName, string Type, bool IsManaged, DateTime? LastPublishTime);

/// <summary>Ce qu'une application canvas est et ce dont elle dépend.</summary>
/// <param name="DependenciesNotRecognised">
/// Renseigné quand l'app porte des dépendances dont la forme n'a pas été comprise. Deux listes vides
/// et « je n'ai pas su lire » se ressemblent : les confondre ferait conclure que l'app ne dépend de
/// rien.
/// </param>
public sealed record CanvasAppDetailView(
    Guid CanvasAppId,
    string Name,
    string DisplayName,
    string? Description,
    string Type,
    bool IsManaged,
    string? Status,
    string? AppVersion,
    string? Owner,
    DateTime? CreatedTime,
    DateTime? LastModifiedTime,
    DateTime? LastPublishTime,
    IReadOnlyList<string> Connectors,
    IReadOnlyList<string> Tables,
    string? DependenciesNotRecognised,
    string Editing);

/// <summary>
/// Applications <b>canvas</b> (L10b) — <b>en lecture</b>.
///
/// <para><b>Pourquoi la lecture seule, et pourquoi c'est un choix et non un renoncement.</b> La
/// proposition #106 prévoyait d'écrire une app canvas par <c>pac canvas pack</c> sur le runner. La
/// documentation officielle, vérifiée le 18/08/2026, dit deux choses qui interdisent d'en faire un
/// socle : <c>pac canvas pack</c> et <c>unpack</c> sont <b>déclarés dépréciés</b> — Microsoft renvoie
/// vers l'intégration Git de Power Platform pour versionner une app canvas —, et <b>aucune</b>
/// commande <c>pac canvas</c> ne déploie un <c>.msapp</c> : il faudrait passer par un
/// <c>pac solution pack</c>, dont la documentation avertit qu'un <c>.msapp</c> manquant fait
/// <b>réussir</b> l'empaquetage en <b>omettant</b> le composant. Fonder une écriture sur une commande
/// dépréciée empilée sur un échec silencieux, c'est construire la panne à retardement.</para>
///
/// <para><b>Ce que ces deux tools apportent malgré tout.</b> Aujourd'hui une app canvas est
/// totalement invisible à l'agent : impossible de dire ce qui existe chez le client, quels
/// connecteurs une app consomme, quelles tables elle touche, ni quand elle a été publiée pour la
/// dernière fois. C'est la moitié des questions d'une TMA. Ces deux tools y répondent, sans binaire
/// externe — <c>canvasapp</c> est une table Dataverse — donc depuis le serveur hébergé aussi.</para>
///
/// <para><b>La suite, quand une écriture sera demandée</b> : l'intégration Git de Power Platform,
/// qui pose la source YAML de l'app dans le dépôt du client. D365ConsultantAgent la traite alors comme il traite
/// déjà le C# d'un plugin — édition en dépôt, relecture en pull request — et c'est la plateforme qui
/// empaquette. Voir ADR-021.</para>
/// </summary>
[McpServerToolType]
public sealed class CanvasAppTools
{
    private const string CommentEditer =
        "This app is NOT modified through D365ConsultantAgent: pac canvas pack/unpack are deprecated and no "
        + "pac command deploys a .msapp. To evolve it, open it in Power Apps Studio, or put it under "
        + "source control with Power Platform Git integration — in which case its YAML source lands "
        + "in the client's repository and is reviewable in a pull request.";

    private readonly IDataverseGateway _dataverse;
    private readonly IRunLifecycleService _runs;
    private readonly IActionLogStore _journal;

    public CanvasAppTools(IDataverseGateway dataverse, IRunLifecycleService runs, IActionLogStore journal)
    {
        _dataverse = dataverse;
        _runs = runs;
        _journal = journal;
    }

    [McpServerTool(Name = "list_canvas_apps")]
    [Description("Lists the CANVAS apps of the environment: id, unique name, display name, type (classic, custom-page, component-library, ...), whether it is managed, and when it was last published. Read-only. A canvas app's unique name is often a GUID, which is why the display name is returned alongside — never designate one by its unique name alone in a report a human will read. Managed apps (Microsoft/ISV) are excluded by default. Canvas apps CANNOT be modified through D365ConsultantAgent: call describe_canvas_app to see why and what the supported route is.")]
    public async Task<IReadOnlyList<CanvasAppView>> ListAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("Include managed apps (Microsoft/ISV). Off by default.")] bool includeManaged = false,
        CancellationToken cancellationToken = default)
    {
        var run = await ResolveAsync(runId, cancellationToken);
        var apps = await _dataverse.ListCanvasAppsAsync(includeManaged, cancellationToken);

        var vue = apps
            .Select(a => new CanvasAppView(a.CanvasAppId, a.Name, a.DisplayName, a.Type, a.IsManaged, a.LastPublishTime))
            .ToList();

        await JournalAsync(run, "list_canvas_apps", new { count = vue.Count, includeManaged }, cancellationToken);
        return vue;
    }

    [McpServerTool(Name = "describe_canvas_app")]
    [Description("Describes one canvas app: identity, type, status, version, owner, creation/modification/publication dates, and — read from the app's own dependency data — the CONNECTORS it consumes and the TABLES it touches. Read-only. This is what answers 'what does this app use?' without opening Power Apps Studio. When the app carries dependency data whose shape could not be read, that is REPORTED rather than returned as two empty lists: an app that seems to depend on nothing is a conclusion, not a reading.")]
    public async Task<CanvasAppDetailView> DescribeAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("Id (GUID) of the canvas app, as returned by list_canvas_apps.")] string canvasAppId,
        CancellationToken cancellationToken = default)
    {
        var run = await ResolveAsync(runId, cancellationToken);
        if (!Guid.TryParse(canvasAppId, out var id))
        {
            throw new McpException($"'{canvasAppId}' is not a valid canvas app id (GUID expected).");
        }

        var app = await _dataverse.GetCanvasAppAsync(id, cancellationToken)
            ?? throw new McpException(
                $"No canvas app {id} in this environment. List them with list_canvas_apps: a canvas "
                + "app's unique name is often a GUID, and confusing it with the id is the usual "
                + "mistake.");

        var dependances = CanvasAppDependencyReader.Read(
            app.ConnectionReferencesJson, app.DatabaseReferencesJson);

        var vue = new CanvasAppDetailView(
            app.CanvasAppId, app.Name, app.DisplayName, app.Description, app.Type, app.IsManaged,
            app.Status, app.AppVersion, app.Owner,
            app.CreatedTime, app.LastModifiedTime, app.LastPublishTime,
            dependances.Connectors, dependances.Tables, dependances.Unrecognised,
            CommentEditer);

        await JournalAsync(run, "describe_canvas_app",
            new
            {
                canvasAppId = id,
                connecteurs = dependances.Connectors.Count,
                tables = dependances.Tables.Count,
                formeNonReconnue = dependances.Unrecognised is not null,
            },
            cancellationToken);

        return vue;
    }

    private async Task<Run> ResolveAsync(string runId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(runId, out var id))
        {
            throw new McpException($"'{runId}' is not a valid run id (GUID expected).");
        }

        return await _runs.GetAsync(id, cancellationToken)
            ?? throw new McpException($"Run '{runId}' does not exist in the current tenant.");
    }

    private Task JournalAsync(Run run, string toolName, object payload, CancellationToken cancellationToken) =>
        _journal.AppendAsync(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = toolName,
            Outcome = ActionOutcome.Success,
            PayloadJson = JsonSerializer.Serialize(payload),
        }, cancellationToken);
}
