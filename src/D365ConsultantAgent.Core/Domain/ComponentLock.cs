namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Logical lock on a Dataverse component (cadrage §8.3): before any modification the agent
/// checks that no other open ticket touches the same component. Acquisition/collision
/// logic arrives with F-005; F-002 persists the lock.
/// </summary>
public class ComponentLock
{
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>Logical identifier of the locked component (metadata id or unique name).</summary>
    public required string ComponentId { get; set; }

    /// <summary>Component type (table, column, view, webresource, ...).</summary>
    public required string ComponentType { get; set; }

    public Guid RunId { get; set; }

    public required string WorkItemId { get; set; }

    public DateTime AcquiredAtUtc { get; set; } = DateTime.UtcNow;

    public DateTime ExpiresAtUtc { get; set; }
}
