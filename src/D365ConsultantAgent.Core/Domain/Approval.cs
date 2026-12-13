namespace D365ConsultantAgent.Core.Domain;

/// <summary>Human validation gates of the run lifecycle.</summary>
public enum ApprovalGate
{
    G1,
    G2
}

/// <summary>
/// Persisted approval of a plan (invariant I2): every write is conditioned on a stored
/// approval whose SHA-256 plan hash is verified server-side, in code. Verification
/// middleware arrives with F-006; F-002 persists the approval.
/// </summary>
public class Approval
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid RunId { get; set; }

    public ApprovalGate Gate { get; set; } = ApprovalGate.G1;

    /// <summary>SHA-256 hash (hex, 64 chars) of the approved plan JSON.</summary>
    public required string PlanHash { get; set; }

    /// <summary>Reference to the artifact storing the full plan.</summary>
    public string? PlanArtifactRef { get; set; }

    /// <summary>Identity of the human approver.</summary>
    public required string ApprovedBy { get; set; }

    public DateTime ApprovedAtUtc { get; set; } = DateTime.UtcNow;
}
