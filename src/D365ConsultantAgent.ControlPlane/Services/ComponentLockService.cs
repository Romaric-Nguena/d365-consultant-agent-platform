using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace D365ConsultantAgent.ControlPlane.Services;

public sealed class ComponentLockService : IComponentLockService
{
    public static readonly TimeSpan DefaultLockDuration = TimeSpan.FromHours(2);

    private readonly ControlPlaneDbContext _db;
    private readonly TimeProvider _time;

    public ComponentLockService(ControlPlaneDbContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public Task<LockAcquisitionResult> AcquireAsync(
        Guid runId,
        string workItemId,
        IReadOnlyCollection<LockRequest> components,
        TimeSpan? duration = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workItemId);
        if (components.Count == 0)
        {
            throw new ArgumentException("At least one component is required.", nameof(components));
        }

        if (components.Any(c => string.IsNullOrWhiteSpace(c.ComponentType) || string.IsNullOrWhiteSpace(c.ComponentId)))
        {
            // Le message nommait « an id » et laissait croire qu'un GUID etait exige : c'est ce qui
            // a fait echouer l'appel pendant la campagne du 18/08 (#117). La cle est une chaine
            // libre — le dire evite de chercher un identifiant qui n'existe pas.
            throw new ArgumentException(
                "Every component to lock needs a type and a name. The name is a free string — the "
                + "component's logical name is enough, no GUID is required: two runs coordinate by "
                + "posting the same key.",
                nameof(components));
        }

        var effectiveDuration = duration ?? DefaultLockDuration;
        if (effectiveDuration <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(duration), "Lock duration must be positive.");
        }

        return AcquireCoreAsync(runId, workItemId, components, effectiveDuration, retryOnRace: true, cancellationToken);
    }

    private async Task<LockAcquisitionResult> AcquireCoreAsync(
        Guid runId,
        string workItemId,
        IReadOnlyCollection<LockRequest> components,
        TimeSpan duration,
        bool retryOnRace,
        CancellationToken cancellationToken)
    {
        var now = _time.GetUtcNow().UtcDateTime;

        // Lazy purge (acceptance criterion 3): expired locks never block an acquisition.
        await PurgeExpiredAsync(cancellationToken);

        var requested = components
            .Select(c => new LockRequest(c.ComponentType.Trim(), c.ComponentId.Trim()))
            .Distinct()
            .ToArray();

        var types = requested.Select(c => c.ComponentType).Distinct().ToArray();
        var ids = requested.Select(c => c.ComponentId).Distinct().ToArray();
        var existing = await _db.ComponentLocks
            .Where(l => types.Contains(l.ComponentType) && ids.Contains(l.ComponentId))
            .ToListAsync(cancellationToken);
        var relevant = existing
            .Where(l => requested.Contains(new LockRequest(l.ComponentType, l.ComponentId)))
            .ToArray();

        // Collision (acceptance criterion 1): all-or-nothing, the holder run is returned.
        var conflicts = relevant
            .Where(l => l.RunId != runId)
            .Select(l => new LockConflict(l.ComponentType, l.ComponentId, l.RunId, l.WorkItemId, l.ExpiresAtUtc))
            .ToArray();
        if (conflicts.Length > 0)
        {
            _db.ChangeTracker.Clear();
            return LockAcquisitionResult.Conflict(conflicts);
        }

        var expiresAt = now + duration;
        foreach (var owned in relevant)
        {
            owned.ExpiresAtUtc = expiresAt; // re-acquisition extends
        }

        var ownedKeys = relevant.Select(l => new LockRequest(l.ComponentType, l.ComponentId)).ToHashSet();
        foreach (var request in requested.Where(r => !ownedKeys.Contains(r)))
        {
            _db.ComponentLocks.Add(new ComponentLock
            {
                ComponentType = request.ComponentType,
                ComponentId = request.ComponentId,
                RunId = runId,
                WorkItemId = workItemId,
                AcquiredAtUtc = now,
                ExpiresAtUtc = expiresAt,
            });
        }

        try
        {
            await _db.SaveChangesAsync(cancellationToken);
            return LockAcquisitionResult.Success();
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            // Another run inserted the same component between our check and our save.
            _db.ChangeTracker.Clear();
            if (retryOnRace)
            {
                return await AcquireCoreAsync(runId, workItemId, components, duration, retryOnRace: false, cancellationToken);
            }

            throw;
        }
    }

    public Task<int> ReleaseAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        return _db.ComponentLocks.Where(l => l.RunId == runId).ExecuteDeleteAsync(cancellationToken);
    }

    public Task<int> PurgeExpiredAsync(CancellationToken cancellationToken = default)
    {
        var now = _time.GetUtcNow().UtcDateTime;
        return _db.ComponentLocks.Where(l => l.ExpiresAtUtc <= now).ExecuteDeleteAsync(cancellationToken);
    }
}
