namespace D365ConsultantAgent.Core.Domain;

/// <summary>Billable unit kinds recorded at the source (cadrage §10.3).</summary>
public enum UsageKind
{
    RunCompleted,
    WriteToolCall,
    LlmTokens,
    JobMinutes,
    BlobStorage
}

/// <summary>
/// One billable usage unit, timestamped and correlated tenant → workItem → runId.
/// Systematic recording arrives with F-403; F-002 persists the record.
/// </summary>
public class UsageRecord
{
    public long Id { get; set; }

    public UsageKind Kind { get; set; }

    public Guid? RunId { get; set; }

    public string? WorkItemId { get; set; }

    public decimal Quantity { get; set; }

    /// <summary>Unit of measure (call, token, minute, byte, ...).</summary>
    public required string Unit { get; set; }

    /// <summary>Optional structured detail (model name, job kind, ...).</summary>
    public string? MetadataJson { get; set; }

    /// <summary>
    /// Utilisateur à l'origine de l'unité (revendication <c>oid</c>). Requis par la licence par
    /// consultant (ADR-008 / O9) : sans lui on ne sait facturer qu'au ticket. Nul quand l'appelant
    /// n'est pas authentifié (dev local, tâches de fond) — « non attribué », jamais inventé.
    /// </summary>
    public string? UserId { get; set; }

    /// <summary>Nom lisible de l'utilisateur, pour les rapports. Jamais utilisé pour autoriser.</summary>
    public string? UserName { get; set; }

    public DateTime OccurredAtUtc { get; set; } = DateTime.UtcNow;
}
