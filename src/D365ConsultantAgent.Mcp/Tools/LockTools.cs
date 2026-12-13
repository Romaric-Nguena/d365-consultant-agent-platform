using System.ComponentModel;
using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

[McpServerToolType]
public sealed class LockTools
{
    private readonly IComponentLockService _locks;
    private readonly IRunLifecycleService _runs;
    private readonly IActionLogStore _journal;

    public LockTools(IComponentLockService locks, IRunLifecycleService runs, IActionLogStore journal)
    {
        _locks = locks;
        _runs = runs;
        _journal = journal;
    }

    [McpServerTool(Name = "acquire_component_locks")]
    [Description("Locks Dataverse components for a run before modifying them. All-or-nothing: on collision, nothing is acquired and the conflicts list names the holding run.")]
    public async Task<LockAcquisitionResult> AcquireComponentLocksAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("Components to lock: a type and a NAME each (an id also works). The lock key is a free string — nothing is resolved in Dataverse; two runs coordinate by posting the same key.")] LockComponentInput[] components,
        [Description("Lock duration in minutes. Defaults to 120.")] int? durationMinutes = null,
        CancellationToken cancellationToken = default)
    {
        var run = await ResolveRunAsync(runId, cancellationToken);

        LockAcquisitionResult result;
        try
        {
            result = await _locks.AcquireAsync(
                run.Id,
                run.WorkItemId,
                components.Select(c => new LockRequest(c.ComponentType, c.Key)).ToArray(),
                durationMinutes is null ? null : TimeSpan.FromMinutes(durationMinutes.Value),
                cancellationToken);
        }
        catch (Exception ex) when (ex is ArgumentException or ArgumentOutOfRangeException)
        {
            throw new McpException(ex.Message);
        }

        await _journal.AppendAsync(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = "acquire_component_locks",
            Outcome = result.Acquired ? ActionOutcome.Success : ActionOutcome.Refused,
            PayloadJson = JsonSerializer.Serialize(new { components, result.Acquired, conflicts = result.Conflicts.Count }),
        }, cancellationToken);

        return result;
    }

    [McpServerTool(Name = "release_locks")]
    [Description("Releases every component lock held by a run.")]
    public async Task<ReleaseLocksResult> ReleaseLocksAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        CancellationToken cancellationToken = default)
    {
        var run = await ResolveRunAsync(runId, cancellationToken);

        var released = await _locks.ReleaseAsync(run.Id, cancellationToken);

        await _journal.AppendAsync(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = "release_locks",
            Outcome = ActionOutcome.Success,
            PayloadJson = $$"""{"released":{{released}}}""",
        }, cancellationToken);

        return new ReleaseLocksResult(released);
    }

    private async Task<Run> ResolveRunAsync(string runId, CancellationToken cancellationToken)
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
/// Un composant à verrouiller. La clé de verrou est une <b>chaîne libre</b> — le plan de contrôle ne
/// résout rien dans Dataverse : deux runs se coordonnent en posant la même clé.
/// </summary>
/// <param name="Name">
/// Le nom du composant. C'est la forme naturelle, et elle était acceptée depuis toujours par
/// <c>ComponentId</c> — mais ce nom de champ faisait croire qu'un GUID était exigé (#117, constaté
/// pendant la campagne du 18/08). Les deux marchent ; celui-ci se lit.
/// </param>
public sealed record LockComponentInput(
    [property: Description("Component type (table, column, view, webresource, ...).")] string ComponentType,
    [property: Description("NAME of the component — the natural form (e.g. contoso_expense).")] string? Name = null,
    [property: Description("Metadata id, when you prefer to lock on the identifier. Either this or name.")] string? ComponentId = null)
{
    /// <summary>La clé retenue : le nom d'abord, l'identifiant en secours.</summary>
    public string Key => string.IsNullOrWhiteSpace(Name) ? ComponentId ?? string.Empty : Name!;
}

public sealed record ReleaseLocksResult(int Released);
