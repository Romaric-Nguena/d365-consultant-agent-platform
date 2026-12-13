namespace D365ConsultantAgent.Core.Domain;

/// <summary>Raised when a run id does not exist in the current tenant.</summary>
public sealed class RunNotFoundException : InvalidOperationException
{
    public RunNotFoundException(Guid runId)
        : base($"Run '{runId}' does not exist in the current tenant.")
    {
        RunId = runId;
    }

    public Guid RunId { get; }
}

/// <summary>
/// Raised when starting a run for a work item that already has an active (non-terminal) run:
/// one ticket = one active run (lock correlation, cadrage §3.1).
/// </summary>
public sealed class DuplicateActiveRunException : InvalidOperationException
{
    public DuplicateActiveRunException(string workItemId, Guid existingRunId, RunState existingState)
        : base($"Work item '{workItemId}' already has an active run '{existingRunId}' (state: {existingState}).")
    {
        WorkItemId = workItemId;
        ExistingRunId = existingRunId;
        ExistingState = existingState;
    }

    public string WorkItemId { get; }

    public Guid ExistingRunId { get; }

    public RunState ExistingState { get; }
}
