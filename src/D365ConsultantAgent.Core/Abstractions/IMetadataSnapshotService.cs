namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>Outcome of a metadata snapshot run.</summary>
public sealed record MetadataSnapshotResult(
    Guid SnapshotId,
    int ComponentCount,
    double DurationSeconds,
    string ArtifactRef,
    string? CommitId,
    bool? GitChanged);

/// <summary>
/// Extracts the environment metadata (tables, solutions, forms, views, plugin steps, flows),
/// normalizes it into deterministic JSON (Git diff-friendly), archives it and loads the
/// knowledge base. Triggered on demand (tool), scheduled and post-delivery later (F-302).
/// </summary>
public interface IMetadataSnapshotService
{
    Task<MetadataSnapshotResult> RunSnapshotAsync(CancellationToken cancellationToken = default);
}
