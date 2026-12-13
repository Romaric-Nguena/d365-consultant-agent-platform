namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>
/// Store for large or binary artifacts (cadrage §7.6): solution exports, reports, large
/// action-log payloads. References follow <c>&lt;tenant&gt;/&lt;workItem&gt;/&lt;runId&gt;/&lt;name&gt;</c>
/// and are always scoped to the ambient tenant — reading another tenant's reference is refused.
/// </summary>
public interface IArtifactStore
{
    /// <summary>Stores the content and returns the artifact reference (tenant-prefixed relative path).</summary>
    Task<string> SaveAsync(
        ArtifactLocation location,
        Stream content,
        string contentType = "application/octet-stream",
        CancellationToken cancellationToken = default);

    /// <summary>Opens an artifact for reading. Throws <see cref="FileNotFoundException"/> when absent.</summary>
    Task<Stream> OpenReadAsync(string reference, CancellationToken cancellationToken = default);

    Task<bool> ExistsAsync(string reference, CancellationToken cancellationToken = default);
}

/// <summary>Logical address of an artifact inside the current tenant: workItem → run → name.</summary>
/// <param name="WorkItemId">Azure DevOps work item id (the ticket).</param>
/// <param name="RunId">Run the artifact belongs to.</param>
/// <param name="Name">File name, optionally with sub-folders (e.g. <c>actionlog/entry.json</c>).</param>
public readonly record struct ArtifactLocation(string WorkItemId, Guid RunId, string Name);
