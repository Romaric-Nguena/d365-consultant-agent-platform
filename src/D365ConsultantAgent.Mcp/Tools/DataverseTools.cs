using System.ComponentModel;
using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

[McpServerToolType]
public sealed class DataverseTools
{
    private readonly IDataverseGateway _dataverse;
    private readonly IActionLogStore _journal;

    public DataverseTools(IDataverseGateway dataverse, IActionLogStore journal)
    {
        _dataverse = dataverse;
        _journal = journal;
    }

    [McpServerTool(Name = "get_environment_info")]
    [Description("Returns the identity of the connected Dataverse Dev environment (organization, version, caller).")]
    public async Task<DataverseEnvironmentInfo> GetEnvironmentInfoAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await _dataverse.GetEnvironmentInfoAsync(cancellationToken);
        }
        catch (DataverseGatewayException ex)
        {
            await JournalErrorAsync("get_environment_info", ex, cancellationToken);
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "list_publishers")]
    [Description("Lists the solution publishers of the connected Dataverse environment with their customization prefixes. The Dataverse default publisher is flagged (its use is forbidden, invariant I8).")]
    public async Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await _dataverse.ListPublishersAsync(cancellationToken);
        }
        catch (DataverseGatewayException ex)
        {
            await JournalErrorAsync("list_publishers", ex, cancellationToken);
            throw new McpException(ex.Message);
        }
    }

    private Task JournalErrorAsync(string toolName, DataverseGatewayException ex, CancellationToken cancellationToken)
    {
        // Connection/credential failures are journaled even outside a run (criterion F-007).
        return _journal.AppendAsync(new ActionLogEntry
        {
            RunId = Guid.Empty,
            WorkItemId = "system",
            ToolName = toolName,
            Outcome = ActionOutcome.Error,
            PayloadJson = JsonSerializer.Serialize(new { error = ex.Message }),
        }, cancellationToken);
    }
}
