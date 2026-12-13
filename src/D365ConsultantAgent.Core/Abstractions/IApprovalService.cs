using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>Persisted, replayable approval of a plan.</summary>
public sealed record ApprovalRecord(
    Guid ApprovalId,
    Guid RunId,
    ApprovalGate Gate,
    string PlanHash,
    string PlanArtifactRef,
    string ApprovedBy,
    DateTime ApprovedAtUtc);

/// <summary>Outcome of a server-side approval check.</summary>
public sealed record ApprovalVerification(
    bool Approved,
    string? Reason,
    ApprovalGate? Gate = null,
    string? ApprovedBy = null,
    DateTime? ApprovedAtUtc = null);

/// <summary>
/// Gates G1/G2 (invariant I2): approvals are persisted with the SHA-256 hash of the approved
/// plan; every write is conditioned on a hash match verified in code — never conversationally.
/// The full plan is stored as an artifact so the approval is replayable in audit.
/// </summary>
public interface IApprovalService
{
    /// <summary>Hashes and stores the plan (artifact), persists the approval, journals it.</summary>
    Task<ApprovalRecord> RecordApprovalAsync(
        Guid runId,
        ApprovalGate gate,
        string planJson,
        string approvedBy,
        CancellationToken cancellationToken = default);

    /// <summary>Checks that <paramref name="planHash"/> matches a persisted approval of the run.</summary>
    Task<ApprovalVerification> VerifyApprovalAsync(Guid runId, string planHash, CancellationToken cancellationToken = default);

    /// <summary>
    /// Write-gate primitive: throws <see cref="ApprovalRequiredException"/> (after journaling the
    /// refusal) unless the run is active and <paramref name="planHash"/> matches a persisted approval.
    /// </summary>
    Task EnsureWriteAllowedAsync(Guid runId, string planHash, string toolName, CancellationToken cancellationToken = default);
}
