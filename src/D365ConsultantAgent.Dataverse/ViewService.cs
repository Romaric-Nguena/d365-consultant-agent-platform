using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Dataverse;

public sealed class ViewService : IViewService
{
    private readonly IRunLifecycleService _runs;
    private readonly IDataverseGateway _dataverse;
    private readonly IActionLogStore _journal;
    private readonly IUsageRecorder _usage;

    public ViewService(
        IRunLifecycleService runs,
        IDataverseGateway dataverse,
        IActionLogStore journal,
        IUsageRecorder usage)
    {
        _runs = runs;
        _dataverse = dataverse;
        _journal = journal;
        _usage = usage;
    }

    public async Task<ViewOperationResult> CreateViewAsync(
        Guid runId, CreateViewInput input, CancellationToken cancellationToken = default)
    {
        var (run, fix) = await ResolveAsync(runId, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.Name);
        if (input.Columns.Count == 0)
        {
            throw new FetchXmlValidationException("the view needs at least one column.");
        }

        try
        {
            var table = await _dataverse.GetTableInfoAsync(input.TableLogicalName.ToLowerInvariant(), cancellationToken);

            // Server-side construction/validation (invariant I3).
            var fetchXml = input.FetchXml ?? ViewXmlEngine.BuildFetchXml(table.LogicalName, input.Columns);
            ViewXmlEngine.ValidateFetchXml(fetchXml, table);
            var layoutXml = ViewXmlEngine.BuildLayoutXml(table, input.Columns);

            var viewId = await _dataverse.CreateViewAsync(
                new DataverseViewSpec(table.LogicalName, input.Name, input.Description, fetchXml, layoutXml),
                cancellationToken);

            await _dataverse.AddSolutionComponentAsync(fix, 26, viewId, false, false, cancellationToken);
            await _dataverse.PublishTableAsync(table.LogicalName, cancellationToken);

            var result = new ViewOperationResult("create_view", fix, viewId, input.Name, table.LogicalName);
            await JournalAsync(run, "create_view", result, cancellationToken);
            return result;
        }
        catch (Exception ex)
        {
            await ActionLogFailure.RecordAsync(_journal, _usage, run, "create_view", ex);
            throw;
        }
    }

    public async Task<ViewOperationResult> UpdateViewFetchXmlAsync(
        Guid runId, UpdateViewFetchXmlInput input, CancellationToken cancellationToken = default)
    {
        var (run, fix) = await ResolveAsync(runId, cancellationToken);

        try
        {
            var view = await _dataverse.GetViewAsync(input.ViewId, cancellationToken);
            if (view.IsManaged)
            {
                throw new InvalidOperationException(
                    $"The view '{view.Name}' ({view.Id}) is managed and cannot be modified.");
            }

            var table = await _dataverse.GetTableInfoAsync(view.TableLogicalName, cancellationToken);

            var fetchAttributes = ViewXmlEngine.ValidateFetchXml(input.FetchXml, table);
            var layoutColumns = input.Columns is { Count: > 0 } ? input.Columns : fetchAttributes;
            var layoutXml = ViewXmlEngine.BuildLayoutXml(table, layoutColumns);

            await _dataverse.UpdateViewAsync(input.ViewId, input.FetchXml, layoutXml, cancellationToken);
            await _dataverse.AddSolutionComponentAsync(fix, 26, input.ViewId, false, false, cancellationToken);
            await _dataverse.PublishTableAsync(table.LogicalName, cancellationToken);

            var result = new ViewOperationResult("update_view_fetchxml", fix, view.Id, view.Name, table.LogicalName);
            await JournalAsync(run, "update_view_fetchxml", result, cancellationToken);
            return result;
        }
        catch (Exception ex)
        {
            await ActionLogFailure.RecordAsync(_journal, _usage, run, "update_view_fetchxml", ex);
            throw;
        }
    }

    private async Task<(Run Run, string Fix)> ResolveAsync(Guid runId, CancellationToken cancellationToken)
    {
        var run = await _runs.GetAsync(runId, cancellationToken)
            ?? throw new RunNotFoundException(runId);
        if (string.IsNullOrWhiteSpace(run.FixSolutionUniqueName))
        {
            throw new InvalidOperationException($"Run '{runId}' has no FIX solution yet: call create_fix_solution first.");
        }

        return (run, run.FixSolutionUniqueName);
    }

    private async Task JournalAsync(Run run, string toolName, ViewOperationResult result, CancellationToken cancellationToken)
    {
        await _journal.AppendAsync(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = toolName,
            Outcome = ActionOutcome.Success,
            PayloadJson = JsonSerializer.Serialize(result),
        }, cancellationToken);

        await _usage.RecordAsync(
            UsageKind.WriteToolCall, 1, "call", run.Id, run.WorkItemId,
            $$"""{"tool":"{{toolName}}","outcome":"success"}""",
            cancellationToken);
    }
}
