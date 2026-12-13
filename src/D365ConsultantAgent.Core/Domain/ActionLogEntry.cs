namespace D365ConsultantAgent.Core.Domain;

/// <summary>Outcome of a journalised tool call.</summary>
public enum ActionOutcome
{
    Success,
    Refused,
    Error
}

/// <summary>
/// Append-only audit journal of every write tool call (invariant I5).
/// Large payloads go to IArtifactStore (blob) and are referenced by <see cref="ArtifactRef"/>;
/// the control database stays light (cadrage §7.6).
/// </summary>
public class ActionLogEntry
{
    public long Id { get; set; }

    public Guid RunId { get; set; }

    /// <summary>Denormalised correlation: tenant → workItem → runId (invariant I5).</summary>
    public required string WorkItemId { get; set; }

    /// <summary>Name of the MCP tool that was invoked.</summary>
    public required string ToolName { get; set; }

    public ActionOutcome Outcome { get; set; } = ActionOutcome.Success;

    /// <summary>Identity of the caller (agent role / user principal).</summary>
    public string? Actor { get; set; }

    /// <summary>Small structured payload (JSONB). Large payloads belong in an artifact.</summary>
    public string? PayloadJson { get; set; }

    /// <summary>Reference to the artifact holding a large payload, if any.</summary>
    public string? ArtifactRef { get; set; }

    public DateTime OccurredAtUtc { get; set; } = DateTime.UtcNow;
}
