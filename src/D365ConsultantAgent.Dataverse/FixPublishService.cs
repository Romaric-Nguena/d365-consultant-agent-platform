using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Dataverse;

/// <summary>
/// Scoped publish (cadrage §7.2): only the FIX content is published — its tables (which carry
/// their columns/views/forms) and its web resources. Never a global publish-all.
/// </summary>
public sealed class FixPublishService : IFixPublishService
{
    private readonly IRunLifecycleService _runs;
    private readonly IDataverseGateway _dataverse;
    private readonly IActionLogStore _journal;
    private readonly IUsageRecorder _usage;

    public FixPublishService(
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

    public async Task<FixPublishResult> PublishFixAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        var run = await _runs.GetAsync(runId, cancellationToken)
            ?? throw new RunNotFoundException(runId);
        if (string.IsNullOrWhiteSpace(run.FixSolutionUniqueName))
        {
            throw new InvalidOperationException($"Run '{runId}' has no FIX solution yet: call create_fix_solution first.");
        }

        var fix = run.FixSolutionUniqueName;

        try
        {
            var components = await _dataverse.GetSolutionComponentsAsync(fix, cancellationToken);

            var tables = new List<string>();
            foreach (var entityComponent in components.Where(c => c.ComponentType == 1))
            {
                var logicalName = await _dataverse.GetTableLogicalNameByMetadataIdAsync(entityComponent.ObjectId, cancellationToken);
                await _dataverse.PublishTableAsync(logicalName, cancellationToken);
                tables.Add(logicalName);
            }

            var webResources = 0;
            foreach (var webResource in components.Where(c => c.ComponentType == 61))
            {
                await _dataverse.PublishWebResourceAsync(webResource.ObjectId, cancellationToken);
                webResources++;
            }

            var result = new FixPublishResult(fix, tables, webResources);

            await _journal.AppendAsync(new ActionLogEntry
            {
                RunId = run.Id,
                WorkItemId = run.WorkItemId,
                ToolName = "publish_customizations",
                Outcome = ActionOutcome.Success,
                PayloadJson = JsonSerializer.Serialize(result),
            }, cancellationToken);
            await _usage.RecordAsync(
                UsageKind.WriteToolCall, 1, "call", run.Id, run.WorkItemId,
                """{"tool":"publish_customizations","outcome":"success"}""",
                cancellationToken);

            return result;
        }
        catch (Exception ex)
        {
            // Une publication qui échoue à mi-parcours laisse une partie des tables publiées : ne
            // rien consigner reviendrait à dire que rien n'a été publié.
            await ActionLogFailure.RecordAsync(_journal, _usage, run, "publish_customizations", ex);
            throw;
        }
    }
}
