using System.ComponentModel;
using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

/// <summary>Un flux de l'environnement, tel qu'on le retrouve.</summary>
public sealed record FlowView(
    Guid FlowId, string Name, string? Description, string State, bool IsManaged, string? Owner, DateTime? ModifiedOn);

/// <summary>Une étape d'un flux, rendue lisible.</summary>
public sealed record FlowStepView(
    string Name,
    string Type,
    string? Kind,
    string? Connector,
    string? OperationId,
    IReadOnlyDictionary<string, string> Parameters,
    IReadOnlyList<string> RunAfter);

/// <summary>Ce qu'un flux fait : son déclencheur, ses étapes, ses connecteurs.</summary>
public sealed record FlowDetailView(
    Guid FlowId,
    string Name,
    string? Description,
    string State,
    bool IsManaged,
    IReadOnlyList<FlowStepView> Triggers,
    IReadOnlyList<FlowStepView> Actions,
    IReadOnlyList<string> Connectors,
    string Editing);

/// <summary>Ce qu'un patch a réellement changé.</summary>
public sealed record FlowPatchResult(
    Guid FlowId, string Step, string Parameter, string? PreviousValue, string NewValue, string Message);

/// <summary>
/// Flux Power Automate (L8 / #105) — <b>lecture et patch ciblé</b>, étape (a) d'ADR-020.
///
/// <para><b>Où l'invariant I1 se joue, et comment il tient.</b> Un flux est un programme : son
/// <c>clientdata</c> porte déclencheur, actions, conditions, boucles. Le laisser écrire par le modèle,
/// c'est littéralement « le LLM génère le JSON d'un composant Dataverse destiné à l'écriture », que I1
/// interdit — un JSON plausible mais faux s'écrit sans erreur, se publie, et ne se découvre qu'à
/// l'exécution, chez l'utilisateur. Ici le modèle n'écrit rien : il <b>désigne</b> une étape et un
/// paramètre par leur nom et fournit une <b>valeur simple</b> ; le serveur relit le JSON existant,
/// localise le nœud et le remplace. La structure du flux est hors d'atteinte <b>par construction</b>.</para>
///
/// <para><b>Ce que ces tools ne font pas</b> : créer un flux, ajouter ou retirer une étape, changer
/// ce qu'une étape appelle. C'est l'étape (b) d'ADR-020 — composition depuis un catalogue fermé de
/// briques assemblées côté serveur — et elle n'est pas livrée.</para>
/// </summary>
[McpServerToolType]
public sealed class FlowTools
{
    private const string CommentEditer =
        "This flow is edited here by TARGETED patch only (patch_flow_parameter: one step, one "
        + "parameter, one simple value). Adding or removing a step, or changing what a step calls, is "
        + "not shipped — that would have the model write part of the program, which invariant I1 "
        + "forbids. For that, go through Power Automate.";

    private readonly IDataverseGateway _dataverse;
    private readonly IRunLifecycleService _runs;
    private readonly IActionLogStore _journal;

    public FlowTools(IDataverseGateway dataverse, IRunLifecycleService runs, IActionLogStore journal)
    {
        _dataverse = dataverse;
        _runs = runs;
        _journal = journal;
    }

    [McpServerTool(Name = "list_flows")]
    [Description("Lists the modern CLOUD FLOWS of the environment (Power Automate): id, name, description, state (Draft means the flow is OFF, Activated means it is running), owner and last modification. Read-only. Only flow DEFINITIONS are returned: activating a flow creates a second row that would otherwise make every running flow appear twice. Managed flows (Microsoft/ISV) are excluded by default — they are readable, never modified.")]
    public async Task<IReadOnlyList<FlowView>> ListAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("Include managed flows (Microsoft/ISV). Off by default.")] bool includeManaged = false,
        CancellationToken cancellationToken = default)
    {
        var run = await ResolveAsync(runId, cancellationToken);
        var flux = await _dataverse.ListFlowsAsync(includeManaged, cancellationToken);

        var vue = flux
            .Select(f => new FlowView(f.FlowId, f.Name, f.Description, f.State, f.IsManaged, f.Owner, f.ModifiedOn))
            .ToList();

        await JournalAsync(run, "list_flows", ActionOutcome.Success,
            new { count = vue.Count, includeManaged }, cancellationToken);

        return vue;
    }

    [McpServerTool(Name = "read_flow")]
    [Description("Reads what a flow actually DOES: its trigger, its steps in order, the CONNECTOR each step uses, the operation it calls, and the step's simple parameters with their current values. Read-only. Only SCALAR parameters are returned, because those are exactly the ones patch_flow_parameter can change — showing the others would suggest they are editable. Step names are the flow's own names with spaces replaced by underscores; read them here rather than guessing them.")]
    public async Task<FlowDetailView> ReadAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("Id (GUID) of the flow, as returned by list_flows.")] string flowId,
        CancellationToken cancellationToken = default)
    {
        var run = await ResolveAsync(runId, cancellationToken);
        var flux = await ChargerAsync(flowId, cancellationToken);

        FlowDefinition definition;
        try
        {
            definition = FlowClientData.Read(flux.ClientDataJson);
        }
        catch (FlowDefinitionException ex)
        {
            throw new McpException(ex.Message);
        }

        var vue = new FlowDetailView(
            flux.FlowId, flux.Name, flux.Description, flux.State, flux.IsManaged,
            [.. definition.Triggers.Select(Vue)],
            [.. definition.Actions.Select(Vue)],
            definition.ConnectionReferences,
            CommentEditer);

        await JournalAsync(run, "read_flow", ActionOutcome.Success,
            new { flowId = flux.FlowId, etapes = definition.Actions.Count }, cancellationToken);

        return vue;
    }

    [McpServerTool(Name = "patch_flow_parameter")]
    [Description("Changes ONE simple value inside a flow: the parameter of one step, designated by NAME. You never send JSON — the server re-reads the flow's own definition, locates the node and replaces it, so the structure of the flow stays out of the model's reach. A step that does not exist, a parameter the step does not have, or a parameter holding a structured value (object or array) are all REFUSED by name: replacing a structure would not be a targeted patch but a rewrite of part of the program. The previous value is returned and journalled so the change can be undone. Managed flows are refused. Requires an approved plan (runId + planHash).")]
    public async Task<FlowPatchResult> PatchParameterAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Id (GUID) of the flow.")] string flowId,
        [Description("Name of the step (action or trigger), exactly as read_flow returns it.")] string step,
        [Description("Name of the parameter within that step, exactly as read_flow returns it.")] string parameter,
        [Description("The new value. A simple value only: text, number or boolean.")] string value,
        CancellationToken cancellationToken = default)
    {
        var run = await ResolveAsync(runId, cancellationToken);
        var flux = await ChargerAsync(flowId, cancellationToken);

        // Meme regle que pour les applications (#113) : on ne modifie pas ce qui vient de Microsoft
        // ou d'un editeur tiers — la prochaine mise a jour ecraserait le travail, en production.
        if (flux.IsManaged)
        {
            await JournalAsync(run, "patch_flow_parameter", ActionOutcome.Refused,
                new { flowId = flux.FlowId, managed = true }, cancellationToken);

            throw new McpException(
                $"Flow '{flux.Name}' is MANAGED: it comes from Microsoft or a third-party "
                + "publisher. Modifying it is forbidden — the customisation would be overwritten by "
                + "the publisher's next update, in production, without warning. Only unmanaged flows "
                + "can be modified.");
        }

        string nouveau;
        string? ancienne;
        try
        {
            (nouveau, ancienne) = FlowClientData.PatchParameter(flux.ClientDataJson, step, parameter, value);
        }
        catch (FlowDefinitionException ex)
        {
            await JournalAsync(run, "patch_flow_parameter", ActionOutcome.Refused,
                new { flowId = flux.FlowId, step, parameter, motif = ex.Message }, cancellationToken);
            throw new McpException(ex.Message);
        }

        await _dataverse.UpdateFlowClientDataAsync(flux.FlowId, nouveau, cancellationToken);

        // L'ancienne valeur est journalisee AVANT tout : un patch ciblé doit pouvoir se defaire, et
        // un journal qui ne dit que « modifie » ne permet pas de revenir en arriere.
        await JournalAsync(run, "patch_flow_parameter", ActionOutcome.Success,
            new { flowId = flux.FlowId, step, parameter, ancienne, nouvelle = value }, cancellationToken);

        var etat = flux.State.Equals("Activated", StringComparison.OrdinalIgnoreCase)
            ? " This flow is ACTIVE: the change applies to its next runs."
            : $" This flow is in state '{flux.State}': it will not run until it is activated.";

        return new FlowPatchResult(
            flux.FlowId, step, parameter, ancienne, value,
            $"Parameter '{parameter}' of step '{step}': '{ancienne ?? "(empty)"}' → '{value}'."
            + etat);
    }

    private static FlowStepView Vue(FlowStep e) =>
        new(e.Name, e.Type, e.Kind, e.Connector, e.OperationId, e.Parameters, e.RunAfter);

    private async Task<DataverseFlow> ChargerAsync(string flowId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(flowId, out var id))
        {
            throw new McpException($"'{flowId}' is not a valid flow id (GUID expected).");
        }

        return await _dataverse.GetFlowAsync(id, cancellationToken)
            ?? throw new McpException(
                $"No flow {id} in this environment. List them with list_flows — and note that only "
                + "flows inside a SOLUTION are reachable by code: those filed under 'My flows' are "
                + "not.");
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

    private Task JournalAsync(
        Run run, string toolName, ActionOutcome outcome, object payload, CancellationToken cancellationToken) =>
        _journal.AppendAsync(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = toolName,
            Outcome = outcome,
            PayloadJson = JsonSerializer.Serialize(payload),
        }, cancellationToken);
}
