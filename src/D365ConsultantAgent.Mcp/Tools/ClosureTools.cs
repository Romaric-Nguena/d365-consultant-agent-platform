using System.ComponentModel;
using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

/// <summary>
/// Post-promotion closure (F-302, behind the central I2 gate): the only tool allowed to
/// delete a solution — and only the run's own unmanaged FIX container, after verifying the
/// release solution holds every component. Components always survive.
/// </summary>
[McpServerToolType]
public sealed class ClosureTools
{
    private readonly IRunClosureService _closure;
    private readonly IRunLifecycleService _runs;
    private readonly IActionLogStore _journal;
    private readonly IUsageRecorder _usage;

    public ClosureTools(
        IRunClosureService closure,
        IRunLifecycleService runs,
        IActionLogStore journal,
        IUsageRecorder usage)
    {
        _closure = closure;
        _runs = runs;
        _journal = journal;
        _usage = usage;
    }

    [McpServerTool(Name = "close_run_post_promotion")]
    [Description("Closes a run after the consultant promoted the FIX content: verifies every FIX component exists in the release solution (refusal with the missing list otherwise), archives the final FIX export, deletes the FIX container (components survive), releases the locks and closes the run. Requires an approved plan (runId + planHash).")]
    public async Task<RunClosureResult> CloseRunAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Unique name of the release solution the components were promoted into.")] string releaseSolution,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(runId, out var id))
        {
            throw new McpException($"'{runId}' is not a valid run id (GUID expected).");
        }

        var run = await _runs.GetAsync(id, cancellationToken)
            ?? throw new McpException($"Run '{runId}' does not exist in the current tenant.");

        try
        {
            var result = await _closure.CloseAsync(id, releaseSolution, cancellationToken);
            await JournalAsync(run, ActionOutcome.Success, result, cancellationToken);
            await _usage.RecordAsync(UsageKind.WriteToolCall, 1, "call", run.Id, run.WorkItemId, """{"outcome":"success"}""", cancellationToken);

            // Billing basis « au ticket traité » (cadrage §10.3, F-403): one RunCompleted per
            // closed run, typed — recorded here because closure is the only path to Closed.
            await _usage.RecordAsync(
                UsageKind.RunCompleted, 1, "run", run.Id, run.WorkItemId,
                JsonSerializer.Serialize(new { type = run.Type.ToString() }), cancellationToken);
            return result;
        }
        catch (PromotionIncompleteException ex)
        {
            await JournalAsync(run, ActionOutcome.Refused, new { reason = ex.Message, ex.Missing }, cancellationToken);
            await _usage.RecordAsync(UsageKind.WriteToolCall, 1, "call", run.Id, run.WorkItemId, """{"outcome":"refused"}""", cancellationToken);
            throw new McpException(ex.Message);
        }
        catch (Exception ex) when (ex is RunNotFoundException
            or InvalidOperationException
            or DataverseGatewayException
            or ArgumentException)
        {
            await JournalAsync(run, ActionOutcome.Error, new { error = ex.Message }, cancellationToken);
            throw new McpException(ex.Message);
        }
    }

    private Task JournalAsync(Run run, ActionOutcome outcome, object payload, CancellationToken cancellationToken)
    {
        return _journal.AppendAsync(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = "close_run_post_promotion",
            Outcome = outcome,
            PayloadJson = JsonSerializer.Serialize(payload),
        }, cancellationToken);
    }
}
