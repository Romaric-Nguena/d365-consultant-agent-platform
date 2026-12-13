using System.ComponentModel;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

/// <summary>
/// View write tools (behind the central I2 gate). FetchXML is validated server-side against
/// the table metadata and the LayoutXML is always built server-side (invariant I3); the table
/// is published (scoped) so the change is visible in the app.
/// </summary>
[McpServerToolType]
public sealed class ViewTools
{
    private readonly IViewService _views;
    private readonly IDataverseGateway _dataverse;

    public ViewTools(IViewService views, IDataverseGateway dataverse)
    {
        _views = views;
        _dataverse = dataverse;
    }

    [McpServerTool(Name = "get_view_fetchxml")]
    [Description("Reads a view AS IT STANDS in the environment: its FetchXML, its layout, whether it is managed. Read-only, live — it does NOT go through the metadata index, so a stale snapshot cannot mislead it. Call it BEFORE update_view_fetchxml, which REPLACES the whole FetchXML: writing from a copy taken elsewhere silently reverts whatever changed since. Same reflex as get_form_xml before patch_form, or get_webresource before upsert_webresource. Designate the view by name (its owning table disambiguates), or by id.")]
    public async Task<DataverseViewInfo> GetViewFetchXmlAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("View display name (e.g. 'Active Expenses'). Give 'table' when two tables share a view name.")] string? name = null,
        [Description("Owning table logical name, to disambiguate a view name.")] string? table = null,
        [Description("View id (GUID), when you already have it — takes precedence over the name.")] string? viewId = null,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(runId, out _))
        {
            throw new McpException($"'{runId}' is not a valid run id (GUID expected).");
        }

        Guid resolu;
        if (!string.IsNullOrWhiteSpace(viewId))
        {
            if (!Guid.TryParse(viewId, out resolu))
            {
                throw new McpException($"'{viewId}' is not a valid view id (GUID expected).");
            }
        }
        else if (!string.IsNullOrWhiteSpace(name))
        {
            // Le nom d'abord, l'identifiant en échappatoire : c'est ce que l'humain connaît, et
            // deviner un GUID est exactement ce qu'on n'attend pas d'un agent (#52, #108).
            resolu = await _dataverse.ResolveAppComponentIdAsync("view", name!, table, cancellationToken)
                ?? throw new McpException(
                    $"No view named '{name}'{(table is null ? string.Empty : $" on '{table}'")} in this "
                    + "environment. Check the name, or give the owning table when two tables share it.");
        }
        else
        {
            throw new McpException("Give the view name, or its id.");
        }

        return await _dataverse.GetViewAsync(resolu, cancellationToken);
    }

    [McpServerTool(Name = "create_view")]
    [Description("Creates a public view on a table (columns → server-built query and layout; optional custom FetchXML is validated in code) and adds it to the run's FIX. Requires an approved plan (runId + planHash).")]
    public Task<ViewOperationResult> CreateViewAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Logical name of the table (e.g. cts_invoice).")] string table,
        [Description("View display name.")] string name,
        [Description("Columns to show, in order (logical names).")] string[] columns,
        [Description("Optional FetchXML query (validated server-side; must target the table and existing columns).")] string? fetchXml = null,
        [Description("View description.")] string? description = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _views.CreateViewAsync(
            id, new CreateViewInput(table, name, columns, fetchXml, description), cancellationToken));
    }

    [McpServerTool(Name = "update_view_fetchxml")]
    [Description("Replaces the FetchXML of an existing unmanaged view (validated server-side; layout rebuilt from the fetch columns or the provided list) and adds the view to the run's FIX. It REPLACES the whole query, so read the view with get_view_fetchxml first and build on what is actually there — a FetchXML taken from the metadata index silently reverts anything changed since the last snapshot. Requires an approved plan (runId + planHash).")]
    public Task<ViewOperationResult> UpdateViewFetchXmlAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("View id (GUID of the savedquery).")] string viewId,
        [Description("New FetchXML query (validated server-side).")] string fetchXml,
        [Description("Layout columns, in order; defaults to the fetch attributes.")] string[]? columns = null,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(viewId, out var vid))
        {
            throw new McpException($"'{viewId}' is not a valid view id (GUID expected).");
        }

        return ExecuteAsync(runId, id => _views.UpdateViewFetchXmlAsync(
            id, new UpdateViewFetchXmlInput(vid, fetchXml, columns), cancellationToken));
    }

    private static async Task<ViewOperationResult> ExecuteAsync(string runId, Func<Guid, Task<ViewOperationResult>> operation)
    {
        if (!Guid.TryParse(runId, out var id))
        {
            throw new McpException($"'{runId}' is not a valid run id (GUID expected).");
        }

        try
        {
            return await operation(id);
        }
        catch (Exception ex) when (ex is RunNotFoundException
            or FetchXmlValidationException
            or InvalidOperationException
            or DataverseGatewayException
            or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }
}
