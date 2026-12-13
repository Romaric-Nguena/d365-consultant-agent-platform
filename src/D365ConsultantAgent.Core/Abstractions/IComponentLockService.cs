namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>One component to lock (Dataverse component id or unique name + its type).</summary>
public readonly record struct LockRequest(string ComponentType, string ComponentId);

/// <summary>A component already held by another run.</summary>
public sealed record LockConflict(
    string ComponentType,
    string ComponentId,
    Guid HolderRunId,
    string HolderWorkItemId,
    DateTime ExpiresAtUtc);

/// <summary>Atomic acquisition outcome: either everything is acquired, or nothing is and the conflicts are listed.</summary>
public sealed record LockAcquisitionResult(bool Acquired, IReadOnlyList<LockConflict> Conflicts)
{
    public static LockAcquisitionResult Success() => new(true, []);

    public static LockAcquisitionResult Conflict(IReadOnlyList<LockConflict> conflicts) => new(false, conflicts);
}

/// <summary>
/// Logical component locks with expiration (cadrage §3.1, §8.3): before any modification the
/// agent locks the target components; a collision returns the holding run instead of failing
/// silently. Expired locks are purged lazily on acquisition.
/// </summary>
public interface IComponentLockService
{
    /// <summary>All-or-nothing acquisition for a run. Re-acquiring components already held by the same run extends their expiration.</summary>
    Task<LockAcquisitionResult> AcquireAsync(
        Guid runId,
        string workItemId,
        IReadOnlyCollection<LockRequest> components,
        TimeSpan? duration = null,
        CancellationToken cancellationToken = default);

    /// <summary>Releases every lock held by the run. Returns the number of released locks.</summary>
    Task<int> ReleaseAsync(Guid runId, CancellationToken cancellationToken = default);

    /// <summary>Deletes expired locks. Returns the number of purged locks.</summary>
    Task<int> PurgeExpiredAsync(CancellationToken cancellationToken = default);
}
