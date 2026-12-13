using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>
/// Records billable usage units at the source (cadrage §10.3), correlated
/// tenant → workItem → runId. Systematic coverage arrives with F-403.
/// </summary>
public interface IUsageRecorder
{
    Task RecordAsync(
        UsageKind kind,
        decimal quantity,
        string unit,
        Guid? runId = null,
        string? workItemId = null,
        string? metadataJson = null,
        CancellationToken cancellationToken = default);
}
