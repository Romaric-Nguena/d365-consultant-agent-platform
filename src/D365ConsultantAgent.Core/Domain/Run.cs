namespace D365ConsultantAgent.Core.Domain;

/// <summary>Type of maintenance request handled by a run.</summary>
public enum RunType
{
    Bug,
    Evolution,
    Analysis
}

/// <summary>
/// Lifecycle states of a run (cadrage §5). Transition rules are enforced by F-005;
/// F-002 only persists the state.
/// </summary>
public enum RunState
{
    Analysis,
    AwaitingG1,
    Implementation,
    Quality,
    AwaitingG2,
    Closed,
    Escalated
}

/// <summary>
/// A run is one agent-assisted intervention on a client Dev environment,
/// correlated to an Azure DevOps work item (ticket).
/// </summary>
public class Run
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Azure DevOps work item id (the "ticket") this run belongs to.</summary>
    public required string WorkItemId { get; set; }

    public RunType Type { get; set; } = RunType.Bug;

    public RunState State { get; set; } = RunState.Analysis;

    /// <summary>Short human-readable summary of the request.</summary>
    public string? Summary { get; set; }

    /// <summary>Unique name of the FIX container solution created for this run (F-101), if any.</summary>
    public string? FixSolutionUniqueName { get; set; }

    /// <summary>When the pre-intervention Git snapshot was taken (first component write, F-106).</summary>
    public DateTime? BeforeSnapshotAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime? ClosedAtUtc { get; set; }
}
