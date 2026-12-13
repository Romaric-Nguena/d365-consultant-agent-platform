using System.ComponentModel;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

[McpServerToolType]
public sealed class ComponentTools
{
    private readonly IFixComponentService _components;
    private readonly IDataverseGateway? _dataverse;

    public ComponentTools(IFixComponentService components, IDataverseGateway? dataverse = null)
    {
        _components = components;
        _dataverse = dataverse;
    }

    /// <summary>
    /// Traduit un composant désigné par son <b>nom</b> en identifiant (#117).
    ///
    /// <para>Tout le produit résout les composants par leur nom depuis #52 puis #104 — c'est ce qui
    /// permet à un agent de travailler sans deviner de GUID. Ces tools faisaient exception, et
    /// c'étaient les deux plus coûteux à se tromper : le <b>verrouillage</b> et le <b>retrait</b>.</para>
    /// </summary>
    private async Task<Guid> ResoudreAsync(
        string componentType, string? componentId, string? name, string? table, CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(componentId))
        {
            return Guid.TryParse(componentId, out var fourni)
                ? fourni
                : throw new McpException($"'{componentId}' is not a valid component id (GUID expected).");
        }

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new McpException(
                $"The '{componentType}' component has neither a name nor an id: give its name "
                + "(the logical name of a table or a column, the name of a view, a form, a "
                + "relationship, an option set or a web resource).");
        }

        if (_dataverse is null)
        {
            throw new McpException(
                "This host has no Dataverse connection, so a component cannot be resolved by name here. "
                + "Pass the component id, or call this tool through the hosted connector.");
        }

        var resolu = await _dataverse.ResolveAppComponentIdAsync(componentType, name!, table, cancellationToken);

        return resolu ?? throw new McpException(
            $"No '{componentType}' component named '{name}' in this environment"
            + (string.IsNullOrWhiteSpace(table) ? string.Empty : $" on table {table}")
            + (componentType.Equals("column", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(table)
                ? ". A column is resolved through its owning table: pass 'table'."
                : ". Check the name, or pass its id."));
    }

    // Write tool (central I2 gate verifies runId + planHash before execution).
    [McpServerTool(Name = "add_component_segmented")]
    [Description("Adds one component/subcomponent to the run's FIX solution — segmented (invariant I4): never a whole table, never automatic bulk dependencies. Designate the component by its NAME (the logical name of a table or column, the name of a view, form, relationship, option set or web resource) and the server resolves the identifier; pass 'table' for a column, since two tables often share a column name. An id is only the escape hatch. A table THIS run created joins with its forms and views — the server works that out from the run's journal, and the result says which happened: 'add-complete' or 'add'. Requires an approved plan (runId + planHash).")]
    public async Task<ComponentOperationResult> AddComponentAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Component type: table, column, relationship, optionset, view, form, webresource.")] string componentType,
        [Description("NAME of the component. Omit only if you pass componentId instead.")] string? name = null,
        [Description("Owning table — REQUIRED for a column, useful for a view or a form.")] string? table = null,
        [Description("Component metadata id (GUID) — escape hatch when the name is ambiguous.")] string? componentId = null,
        [Description("Leave it out. The server decides from the run's journal: a table THIS run created joins the FIX with its forms and views, any other table stays segmented (I4). Set it to true only when the journal cannot tell — the known case is a create_table that timed out client-side, which journals a failure with no metadata id, so nothing ties the table to this run any more. Setting it to true on a CLIENT table would drag their model into the solution.")] bool? includeSubcomponents = null,
        CancellationToken cancellationToken = default)
    {
        var cid = await ResoudreAsync(componentType, componentId, name, table, cancellationToken);
        return await ExecuteAsync(runId, componentType, cid.ToString(),
            (id, c, ct) => _components.AddComponentAsync(id, componentType, c, includeSubcomponents, ct), cancellationToken);
    }

    // Write tool (central I2 gate).
    [McpServerTool(Name = "remove_component")]
    [Description("Removes one component from the run's FIX solution (the container reference only — the component itself is never deleted from the environment). Designate the component by its NAME and the server resolves the identifier; pass 'table' for a column. An id is only the escape hatch. Requires an approved plan (runId + planHash).")]
    public async Task<ComponentOperationResult> RemoveComponentAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Component type: table, column, relationship, optionset, view, form, webresource.")] string componentType,
        [Description("NAME of the component. Omit only if you pass componentId instead.")] string? name = null,
        [Description("Owning table — REQUIRED for a column, useful for a view or a form.")] string? table = null,
        [Description("Component metadata id (GUID) — escape hatch when the name is ambiguous.")] string? componentId = null,
        CancellationToken cancellationToken = default)
    {
        var cid = await ResoudreAsync(componentType, componentId, name, table, cancellationToken);
        return await ExecuteAsync(runId, componentType, cid.ToString(),
            (id, c, ct) => _components.RemoveComponentAsync(id, componentType, c, ct), cancellationToken);
    }

    [McpServerTool(Name = "check_missing_dependencies")]
    [Description("Detects the dependencies required by the FIX solution content but missing from it — run this before any export. 'missing' lists the REAL blockers: components this run created or modified that were left out of the FIX. 'preexisting' lists the client's own components the FIX merely REFERENCES without having touched them (the other columns of a form you patched): they already exist in the client's environment, they are reported for information and never block — adding them would drag the whole data model into a solution meant to stay segmented (invariant I4). 'providedByTarget' lists managed components (Microsoft or ISV) that ship with the target. 'exportReady' only counts the blockers.")]
    public async Task<MissingDependencyReport> CheckMissingDependenciesAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        CancellationToken cancellationToken = default)
    {
        var id = ParseRunId(runId);
        try
        {
            return await _components.CheckMissingDependenciesAsync(id, cancellationToken);
        }
        catch (Exception ex) when (ex is RunNotFoundException or InvalidOperationException or DataverseGatewayException)
        {
            throw new McpException(ex.Message);
        }
    }

    private async Task<ComponentOperationResult> ExecuteAsync(
        string runId,
        string componentType,
        string componentId,
        Func<Guid, Guid, CancellationToken, Task<ComponentOperationResult>> operation,
        CancellationToken cancellationToken)
    {
        var id = ParseRunId(runId);
        if (!Guid.TryParse(componentId, out var cid))
        {
            throw new McpException($"'{componentId}' is not a valid component id (GUID expected).");
        }

        try
        {
            return await operation(id, cid, cancellationToken);
        }
        catch (Exception ex) when (ex is RunNotFoundException
            or InvalidOperationException
            or DataverseGatewayException
            or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }

    private static Guid ParseRunId(string runId)
    {
        if (!Guid.TryParse(runId, out var id))
        {
            throw new McpException($"'{runId}' is not a valid run id (GUID expected).");
        }

        return id;
    }
}
