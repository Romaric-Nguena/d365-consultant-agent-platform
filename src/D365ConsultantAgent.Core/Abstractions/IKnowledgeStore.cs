namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>One normalized component loaded into the knowledge base.</summary>
public sealed record KnowledgeComponentRecord(
    string ComponentType,
    string Name,
    string? DisplayName,
    string? ParentTable,
    string DataJson);

/// <summary>Header of a loaded snapshot.</summary>
public sealed record KnowledgeSnapshotInfo(Guid Id, DateTime TakenAtUtc, int ComponentCount);

/// <summary>
/// Structured search query: every filter is optional and they combine (AND). Text matches
/// names, display names and the component payload (cross queries like "views referencing
/// column X" = Text: the column + ComponentType: view).
/// </summary>
public sealed record KnowledgeSearchQuery(
    string? Text = null,
    string? ComponentType = null,
    string? ParentTable = null,
    int MaxResults = 25);

/// <summary>One search hit (without the full payload — fetch it via GetComponentDefinitionAsync).</summary>
public sealed record KnowledgeSearchHit(
    string ComponentType,
    string Name,
    string? DisplayName,
    string? ParentTable);

/// <summary>
/// Knowledge base of the tenant (cadrage §7.3): JSONB component records fed by metadata
/// snapshots. Reload replaces the whole content — idempotent by construction.
/// </summary>
public interface IKnowledgeStore
{
    /// <summary>
    /// Replaces the knowledge content with the given components. When <paramref name="componentTypeScope"/>
    /// is provided, only components of those types are replaced — so the metadata snapshot and the
    /// code index coexist without wiping each other. Null scope replaces everything.
    /// </summary>
    Task<KnowledgeSnapshotInfo> ReplaceSnapshotAsync(
        IReadOnlyList<KnowledgeComponentRecord> components,
        IReadOnlyCollection<string>? componentTypeScope = null,
        CancellationToken cancellationToken = default);

    Task<KnowledgeSnapshotInfo?> GetLatestSnapshotAsync(CancellationToken cancellationToken = default);

    /// <summary>Structured search (name/type/parent + PostgreSQL full-text over the payload).</summary>
    Task<IReadOnlyList<KnowledgeSearchHit>> SearchAsync(
        KnowledgeSearchQuery query,
        CancellationToken cancellationToken = default);

    /// <summary>Returns the normalized JSON payload of one component, or null when absent.</summary>
    Task<string?> GetComponentDefinitionAsync(
        string componentType,
        string name,
        string? parentTable = null,
        CancellationToken cancellationToken = default);
}
