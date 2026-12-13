namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>
/// Delivery report of a run (cadrage §5 étape 6): aggregates the action journal, approvals,
/// quality results and snapshots into a Markdown restitution, archived as an artifact and
/// committed under tickets/&lt;WI&gt;/ in the customizations repo when one is configured.
/// </summary>
public interface IDeliveryReportService
{
    Task<DeliveryReport> GenerateAsync(Guid runId, CancellationToken cancellationToken = default);
}

/// <summary>Generated delivery report and where it lives.</summary>
public sealed record DeliveryReport(
    string WorkItemId,
    string Markdown,
    string ArtifactRef,
    string? RepoRelativePath,
    string? CommitId);
