using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.ControlPlane.Repositories;

/// <summary>
/// Écrit les unités d'usage dans ff_usage du schéma tenant courant (cadrage §10.3).
/// L'utilisateur est estampillé depuis <see cref="ICallerContext"/> — identité **ambiante**,
/// jamais passée en paramètre : aucun site d'appel ne peut l'oublier (ADR-008 / O9).
/// </summary>
public sealed class UsageRecorder : IUsageRecorder
{
    private readonly ControlPlaneDbContext _db;
    private readonly TimeProvider _time;
    private readonly ICallerContext _caller;

    public UsageRecorder(ControlPlaneDbContext db, TimeProvider time, ICallerContext caller)
    {
        _db = db;
        _time = time;
        _caller = caller;
    }

    public async Task RecordAsync(
        UsageKind kind,
        decimal quantity,
        string unit,
        Guid? runId = null,
        string? workItemId = null,
        string? metadataJson = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(unit);

        _db.UsageRecords.Add(new UsageRecord
        {
            Kind = kind,
            Quantity = quantity,
            Unit = unit,
            RunId = runId,
            WorkItemId = workItemId,
            MetadataJson = metadataJson,
            UserId = _caller.UserId,
            UserName = _caller.UserName,
            OccurredAtUtc = _time.GetUtcNow().UtcDateTime,
        });
        await _db.SaveChangesAsync(cancellationToken);
    }
}
