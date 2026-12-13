using System.ComponentModel;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

[McpServerToolType]
public sealed class RunTools
{
    private readonly IRunLifecycleService _runs;
    private readonly IActionLogStore _journal;

    public RunTools(IRunLifecycleService runs, IActionLogStore journal)
    {
        _runs = runs;
        _journal = journal;
    }

    [McpServerTool(Name = "start_run")]
    [Description("Starts a run for an Azure DevOps work item (one active run per ticket). The run begins in the Analysis state.")]
    public async Task<RunStateResult> StartRunAsync(
        [Description("Azure DevOps work item id (the ticket).")] string workItemId,
        [Description("Run type: bug, evolution or analysis. Defaults to bug.")] string? runType = null,
        [Description("Short summary of the request.")] string? summary = null,
        CancellationToken cancellationToken = default)
    {
        var type = RunType.Bug;
        if (runType is not null && !Enum.TryParse(runType, ignoreCase: true, out type))
        {
            throw new McpException($"Unknown run type '{runType}'. Expected: bug, evolution or analysis.");
        }

        Run run;
        try
        {
            run = await _runs.StartRunAsync(workItemId, type, summary, cancellationToken);
        }
        catch (Exception ex) when (ex is DuplicateActiveRunException or ArgumentException)
        {
            throw new McpException(ex.Message);
        }

        await _journal.AppendAsync(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = "start_run",
            Outcome = ActionOutcome.Success,
            PayloadJson = $$"""{"type":"{{run.Type}}","state":"{{run.State}}"}""",
        }, cancellationToken);

        return RunStateResult.From(run);
    }

    [McpServerTool(Name = "escalate_run")]
    [Description("Escalates a run to a human (terminal state, invariant I6): suspicious ticket content, blocked situation or out-of-scope request. No write tool may run afterwards. Give the precise reason.")]
    public async Task<RunStateResult> EscalateRunAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("Why the run is escalated (screening flags, blocker, out of scope...).")] string reason,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(runId, out var id))
        {
            throw new McpException($"'{runId}' is not a valid run id (GUID expected).");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        Run run;
        try
        {
            run = await _runs.TransitionAsync(id, RunState.Escalated, cancellationToken);
        }
        catch (Exception ex) when (ex is RunNotFoundException or InvalidRunStateTransitionException or InvalidOperationException)
        {
            throw new McpException(ex.Message);
        }

        await _journal.AppendAsync(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = "escalate_run",
            Outcome = ActionOutcome.Success,
            PayloadJson = System.Text.Json.JsonSerializer.Serialize(new { reason }),
        }, cancellationToken);

        return RunStateResult.From(run);
    }

    [McpServerTool(Name = "get_run_state")]
    [Description("Returns the state of a run, WITH its real last activity. Read 'lastActionUtc' and 'actionCount', not 'updatedAtUtc': the state only moves at lifecycle events, so 'updatedAtUtc' freezes at the last one while the run keeps working. A run that delivered everything still reads AwaitingG2 — that state means 'G2 granted, not yet promoted', NOT 'the delivery did not happen'. When the two disagree, 'note' says so. Use get_run_journal to see what actually ran.")]
    public async Task<RunStateResult> GetRunStateAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        CancellationToken cancellationToken = default)
    {
        var run = await LireRunAsync(runId, cancellationToken);
        var journal = await _journal.GetByRunAsync(run.Id, cancellationToken);
        return RunStateResult.From(run, journal);
    }

    [McpServerTool(Name = "get_run_journal")]
    [Description("Returns the append-only action journal of a run: every tool call with its outcome and its FULL payload, oldest first. READ-ONLY — no planHash, no write, nothing committed. This is the authoritative account of what the run did, and the first thing to read when a state, a result or a report looks wrong. Two cautions. It records what D365CONSULTANTAGENT did, never what changed in the environment by other means, so an entry can be true and the environment still differ. And a journal ages exactly like a metadata index: an entry saying a component was left broken proves it was broken THEN, not now — read the component live before acting on it.")]
    public async Task<RunJournalResult> GetRunJournalAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("Keep only the most recent N entries (the result still reads oldest first). Omit for the whole journal.")] int? limit = null,
        CancellationToken cancellationToken = default)
    {
        var run = await LireRunAsync(runId, cancellationToken);
        var entrees = await _journal.GetByRunAsync(run.Id, cancellationToken);

        var ordonnees = entrees.OrderBy(e => e.OccurredAtUtc).ThenBy(e => e.Id).ToList();
        var retenues = limit is > 0 && ordonnees.Count > limit
            ? ordonnees.Skip(ordonnees.Count - limit.Value).ToList()
            : ordonnees;

        return new RunJournalResult(
            run.Id,
            run.WorkItemId,
            run.State.ToString(),
            ordonnees.Count,
            retenues.Count,
            retenues.Select(e => new RunJournalEntry(
                e.OccurredAtUtc, e.ToolName, e.Outcome.ToString(), e.Actor, e.PayloadJson, e.ArtifactRef)).ToList());
    }

    private async Task<Run> LireRunAsync(string runId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(runId, out var id))
        {
            throw new McpException($"'{runId}' is not a valid run id (GUID expected).");
        }

        return await _runs.GetAsync(id, cancellationToken)
            ?? throw new McpException($"Run '{runId}' does not exist in the current tenant.");
    }
}

/// <summary>
/// Le journal d'un run, en lecture seule (#148).
///
/// <para><b>Pourquoi ce tool existe.</b> Le 25/08/2026, une session voulait comprendre ce qu'un run
/// avait réellement fait. Le seul moyen d'atteindre le journal était d'appeler
/// <c>generate_delivery_report</c> — une <b>écriture</b> de livraison qui commite un rapport dans le
/// dépôt du client. Elle a donc obtenu son diagnostic comme effet de bord de la production d'un
/// artefact de livraison, sur un ticket déjà livré. Et le rapport tronque chaque charge utile en
/// plein milieu d'un champ, ce qui a laissé une question sans réponse.</para>
///
/// <para>L'artefact de diagnostic le plus précieux du produit ne doit pas coûter un commit.</para>
/// </summary>
public sealed record RunJournalResult(
    Guid RunId,
    string WorkItemId,
    string State,
    int TotalEntries,
    int ReturnedEntries,
    IReadOnlyList<RunJournalEntry> Entries);

/// <summary>Une entrée du journal, charge utile <b>entière</b> — c'est tout l'intérêt.</summary>
public sealed record RunJournalEntry(
    DateTime OccurredAtUtc,
    string ToolName,
    string Outcome,
    string? Actor,
    string? PayloadJson,
    string? ArtifactRef);

/// <param name="LastActionUtc">
/// La dernière activité <b>réelle</b> du run, prise dans le journal — et non
/// <see cref="UpdatedAtUtc"/>, qui ne bouge qu'aux événements de cycle de vie.
/// </param>
/// <param name="Note">
/// Renseigné uniquement quand l'état peut tromper (#118 : pas d'avertissement permanent).
/// </param>
public sealed record RunStateResult(
    Guid RunId,
    string WorkItemId,
    string Type,
    string State,
    string? Summary,
    DateTime CreatedAtUtc,
    DateTime UpdatedAtUtc,
    DateTime? ClosedAtUtc,
    DateTime? LastActionUtc = null,
    int ActionCount = 0,
    string? Note = null)
{
    public static RunStateResult From(Run run) => From(run, []);

    public static RunStateResult From(Run run, IReadOnlyList<ActionLogEntry> journal)
    {
        var derniere = journal.Count == 0 ? (DateTime?)null : journal.Max(e => e.OccurredAtUtc);

        // Le run 209 a execute toute sa sequence de livraison le 21/08 et affichait encore
        // AwaitingG2 quatre jours plus tard, updatedAtUtc fige a l'horodatage de record_approval.
        // Une session en a conclu que le ticket n'avait jamais ete livre. L'etat n'etait pas faux —
        // il n'y a pas d'etat « livre, pas encore promu » — mais il ne disait pas ce qu'il ne
        // couvrait pas, et rien ne montrait les treize appels qui avaient suivi.
        string? note = null;
        if (derniere is not null && derniere > run.UpdatedAtUtc.AddMinutes(1))
        {
            note = $"The run has worked since its state last moved: {journal.Count} journalled "
                + $"actions, the most recent at {derniere:u}, while 'updatedAtUtc' froze at "
                + $"{run.UpdatedAtUtc:u}. The state only advances at lifecycle events. "
                + (run.State == RunState.AwaitingG2
                    ? "AwaitingG2 means G2 was granted and the run is not promoted yet — it does NOT "
                      + "mean the delivery did not happen. "
                    : string.Empty)
                + "Read get_run_journal before concluding anything from this state.";
        }

        return new RunStateResult(
            run.Id,
            run.WorkItemId,
            run.Type.ToString(),
            run.State.ToString(),
            run.Summary,
            run.CreatedAtUtc,
            run.UpdatedAtUtc,
            run.ClosedAtUtc,
            derniere,
            journal.Count,
            note);
    }
}
