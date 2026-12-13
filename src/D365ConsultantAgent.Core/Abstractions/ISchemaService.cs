namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>Supported record ownership models for new tables (maker UI: "User or team" / "Organization").</summary>
public static class SchemaTableOwnership
{
    public const string UserOrTeam = "user_or_team";
    public const string Organization = "organization";

    public static readonly IReadOnlyCollection<string> Supported = [UserOrTeam, Organization];
}

/// <summary>Input for create_table: a custom table with its primary name column. Ownership defaults to user_or_team.</summary>
public sealed record CreateTableInput(
    string SchemaName,
    string DisplayName,
    string? PluralDisplayName = null,
    string? Description = null,
    string? PrimaryNameSchemaName = null,
    string? PrimaryNameDisplayName = null,
    string? Ownership = null);

/// <summary>Supported column types (write scope MVP).</summary>
public static class SchemaColumnTypes
{
    /// <summary>
    /// Les types qu'on sait créer.
    ///
    /// <para><c>currency</c> a été ajouté le 21/08/2026 (#122) : le ticket 204 demandait un plafond
    /// à comparer à un montant de type Money, et il n'existait aucun moyen d'en créer un. Le
    /// plafond ne pouvait donc être qu'un décimal nu, sans devise attachée — une comparaison juste
    /// seulement tant que tout le monde saisit dans la même devise. La table des conventions de
    /// nommage, elle, portait déjà la règle <c>&lt;prefix&gt;_&lt;name&gt;currency</c> : seul le
    /// chemin d'écriture manquait.</para>
    /// </summary>
    public static readonly IReadOnlyCollection<string> Supported =
        ["text", "multiline", "integer", "decimal", "datetime", "date", "boolean", "choice", "currency"];
}

/// <summary>Input for create_column. For type 'choice', GlobalOptionSetName references an existing global option set.</summary>
public sealed record CreateColumnInput(
    string TableLogicalName,
    string SchemaName,
    string DisplayName,
    string Type,
    string? Description = null,
    bool Required = false,
    int? MaxLength = null,
    string? GlobalOptionSetName = null);

/// <summary>
/// Input for create_relationship: 1:N with its lookup column on the many side. A null
/// SchemaName is generated server-side from the documented motif
/// [prefix]_[parent]_1toN_[child]_[key] (F-204b); a provided name must match it.
/// </summary>
public sealed record CreateRelationshipInput(
    string? SchemaName,
    string ReferencedTable,
    string ReferencingTable,
    string LookupSchemaName,
    string LookupDisplayName);

/// <summary>Input for create_optionset: a global option set. Option values are assigned by the platform.</summary>
public sealed record CreateOptionSetInput(
    string Name,
    string DisplayName,
    IReadOnlyList<string> Options);

/// <summary>Input for update_table: only the provided fields change (null = untouched).</summary>
public sealed record UpdateTableInput(
    string TableLogicalName,
    string? DisplayName = null,
    string? PluralDisplayName = null,
    string? Description = null);

/// <summary>
/// Input for update_column: only the provided fields change (null = untouched).
/// Note: the required level is out of scope — the platform silently ignores it on
/// UpdateAttribute (known quirk, see STATUS journal 13/07/2026).
/// </summary>
public sealed record UpdateColumnInput(
    string TableLogicalName,
    string ColumnLogicalName,
    string? DisplayName = null,
    string? Description = null,
    int? MaxLength = null);

/// <summary>Input for update_optionset: add options and/or relabel one existing option (by value).</summary>
public sealed record UpdateOptionSetInput(
    string Name,
    IReadOnlyList<string>? AddOptions = null,
    int? RelabelValue = null,
    string? RelabelLabel = null);

/// <summary>Outcome of a schema operation: what was created and what was added to the FIX.</summary>
public sealed record SchemaOperationResult(
    string Operation,
    string SolutionUniqueName,
    string SchemaName,
    Guid MetadataId,
    IReadOnlyList<string> ComponentsAddedToFix);

/// <summary>
/// Schema write operations of the run's FIX (cadrage §3.3): every schema name is validated
/// against the prefix of the FIX solution's publisher, and every created component is added
/// to the FIX automatically — segmented (invariant I4).
/// </summary>
public interface ISchemaService
{
    Task<SchemaOperationResult> CreateTableAsync(Guid runId, CreateTableInput input, CancellationToken cancellationToken = default);

    Task<SchemaOperationResult> CreateColumnAsync(Guid runId, CreateColumnInput input, CancellationToken cancellationToken = default);

    Task<SchemaOperationResult> CreateRelationshipAsync(Guid runId, CreateRelationshipInput input, CancellationToken cancellationToken = default);

    Task<SchemaOperationResult> CreateOptionSetAsync(Guid runId, CreateOptionSetInput input, CancellationToken cancellationToken = default);

    Task<SchemaOperationResult> UpdateTableAsync(Guid runId, UpdateTableInput input, CancellationToken cancellationToken = default);

    Task<SchemaOperationResult> UpdateColumnAsync(Guid runId, UpdateColumnInput input, CancellationToken cancellationToken = default);

    Task<SchemaOperationResult> UpdateOptionSetAsync(Guid runId, UpdateOptionSetInput input, CancellationToken cancellationToken = default);
}
