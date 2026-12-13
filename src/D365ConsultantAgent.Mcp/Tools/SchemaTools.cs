using System.ComponentModel;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

/// <summary>
/// Schema write tools (all behind the central I2 gate). Every schema name is validated
/// server-side against the prefix of the publisher retained for the run's FIX; every created
/// component joins the FIX automatically, segmented (I4).
/// </summary>
[McpServerToolType]
public sealed class SchemaTools
{
    private readonly ISchemaService _schema;

    public SchemaTools(ISchemaService schema)
    {
        _schema = schema;
    }

    [McpServerTool(Name = "create_table")]
    [Description("Creates a custom table (with its primary name column) and adds it to the run's FIX, segmented. Schema names must carry the publisher prefix of the FIX. Requires an approved plan (runId + planHash).")]
    public Task<SchemaOperationResult> CreateTableAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Table schema name, prefixed (e.g. cts_invoice).")] string schemaName,
        [Description("Display name (singular).")] string displayName,
        [Description("Display name (plural). Defaults to displayName + 's'.")] string? pluralDisplayName = null,
        [Description("Description of the table.")] string? description = null,
        [Description("Primary name column schema name. Defaults to <prefix>_name.")] string? primaryNameSchemaName = null,
        [Description("Primary name column display name. Defaults to 'Name'.")] string? primaryNameDisplayName = null,
        [Description("Record ownership: user_or_team (default) or organization.")] string? ownership = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _schema.CreateTableAsync(
            id,
            new CreateTableInput(schemaName, displayName, pluralDisplayName, description, primaryNameSchemaName, primaryNameDisplayName, ownership),
            cancellationToken));
    }

    [McpServerTool(Name = "create_column")]
    [Description("Creates a column on a table and adds it to the run's FIX, segmented. Types: text, multiline, integer, decimal, datetime, date, boolean, choice (with globalOptionSet), currency. Use 'currency' for any amount of money rather than 'decimal': a decimal carries no currency, so comparing it against a Money column is only right while everyone types in the same currency. A currency column follows the CURRENCY's precision, not a fixed one. Be aware of what the platform adds by itself: the first currency column on a table brings transactioncurrencyid and exchangerate WITH IT, plus a _base column per amount — on a client's existing table those system columns appear without you asking. Requires an approved plan (runId + planHash).")]
    public Task<SchemaOperationResult> CreateColumnAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Logical name of the table (e.g. cts_invoice).")] string table,
        [Description("Column schema name, prefixed (e.g. cts_duedate).")] string schemaName,
        [Description("Display name.")] string displayName,
        [Description("Column type: text, multiline, integer, decimal, datetime, date, boolean, choice, currency.")] string type,
        [Description("Description of the column.")] string? description = null,
        [Description("Business-required when true.")] bool required = false,
        [Description("Max length for text/multiline.")] int? maxLength = null,
        [Description("Global option set name (required for type 'choice').")] string? globalOptionSet = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _schema.CreateColumnAsync(
            id,
            new CreateColumnInput(table, schemaName, displayName, type, description, required, maxLength, globalOptionSet),
            cancellationToken));
    }

    [McpServerTool(Name = "create_relationship")]
    [Description("Creates a 1:N relationship (with its lookup column on the many side) and adds both to the run's FIX, segmented. The relationship schema name follows the convention [prefix]_[parent]_1toN_[child]_[key] — omit it to let the server generate it. Requires an approved plan (runId + planHash).")]
    public Task<SchemaOperationResult> CreateRelationshipAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Referenced table (the 1 side, e.g. account).")] string referencedTable,
        [Description("Referencing table (the N side, carries the lookup).")] string referencingTable,
        [Description("Lookup column schema name, prefixed, suffix 'id' (e.g. cts_accountid).")] string lookupSchemaName,
        [Description("Lookup column display name.")] string lookupDisplayName,
        [Description("Relationship schema name. Omit to generate the conforming name ([prefix]_[parent]_1toN_[child]_[key]); a provided name must match it.")] string? schemaName = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _schema.CreateRelationshipAsync(
            id,
            new CreateRelationshipInput(schemaName, referencedTable, referencingTable, lookupSchemaName, lookupDisplayName),
            cancellationToken));
    }

    [McpServerTool(Name = "create_optionset")]
    [Description("Creates a global option set (choice list) and adds it to the run's FIX. Option values are assigned by the platform. Requires an approved plan (runId + planHash).")]
    public Task<SchemaOperationResult> CreateOptionSetAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Option set name, prefixed (e.g. cts_invoicestatus).")] string name,
        [Description("Display name.")] string displayName,
        [Description("Option labels, in order.")] string[] options,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _schema.CreateOptionSetAsync(
            id, new CreateOptionSetInput(name, displayName, options), cancellationToken));
    }

    [McpServerTool(Name = "update_table")]
    [Description("Updates the labels/description of an existing unmanaged table (null = untouched) and adds it to the run's FIX, segmented. Legacy prefixes are allowed. Requires an approved plan (runId + planHash).")]
    public Task<SchemaOperationResult> UpdateTableAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Logical name of the table (e.g. cts_invoice).")] string table,
        [Description("New display name (singular).")] string? displayName = null,
        [Description("New display name (plural).")] string? pluralDisplayName = null,
        [Description("New description.")] string? description = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _schema.UpdateTableAsync(
            id, new UpdateTableInput(table, displayName, pluralDisplayName, description), cancellationToken));
    }

    [McpServerTool(Name = "update_column")]
    [Description("Updates an existing unmanaged column (label, description, required level, max length for text; null = untouched) and adds it to the run's FIX. Legacy prefixes are allowed. Requires an approved plan (runId + planHash).")]
    public Task<SchemaOperationResult> UpdateColumnAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Logical name of the table (e.g. cts_invoice).")] string table,
        [Description("Logical name of the column (e.g. cts_duedate).")] string column,
        [Description("New display name.")] string? displayName = null,
        [Description("New description.")] string? description = null,
        [Description("New max length (text/multiline only).")] int? maxLength = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _schema.UpdateColumnAsync(
            id, new UpdateColumnInput(table, column, displayName, description, maxLength), cancellationToken));
    }

    [McpServerTool(Name = "update_optionset")]
    [Description("Adds options to an existing unmanaged global option set and/or relabels one option (by value), then adds it to the run's FIX. Requires an approved plan (runId + planHash).")]
    public Task<SchemaOperationResult> UpdateOptionSetAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Global option set name (e.g. cts_invoicestatus).")] string name,
        [Description("Option labels to add, in order.")] string[]? addOptions = null,
        [Description("Value of the option to relabel.")] int? relabelValue = null,
        [Description("New label for the relabeled option.")] string? relabelLabel = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _schema.UpdateOptionSetAsync(
            id, new UpdateOptionSetInput(name, addOptions, relabelValue, relabelLabel), cancellationToken));
    }

    private static async Task<SchemaOperationResult> ExecuteAsync(string runId, Func<Guid, Task<SchemaOperationResult>> operation)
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
            or PrefixViolationException
            or InvalidOperationException
            or DataverseGatewayException
            or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }
}
