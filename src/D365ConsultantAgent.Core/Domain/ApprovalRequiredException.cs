namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Raised when a write tool is invoked without a valid persisted approval of the current plan
/// (invariant I2). The refusal is always journaled before this is thrown.
/// </summary>
public sealed class ApprovalRequiredException : InvalidOperationException
{
    public ApprovalRequiredException(Guid runId, string toolName, string reason)
        : base($"Write tool '{toolName}' refused for run '{runId}': {reason} (invariant I2 — record_approval first).")
    {
        RunId = runId;
        ToolName = toolName;
        Reason = reason;
    }

    public Guid RunId { get; }

    public string ToolName { get; }

    public string Reason { get; }
}
