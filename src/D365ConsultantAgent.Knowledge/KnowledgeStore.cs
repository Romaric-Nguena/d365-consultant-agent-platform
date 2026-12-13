using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace D365ConsultantAgent.Knowledge;

/// <summary>
/// EF-backed knowledge store: reload replaces the whole component set inside one transaction,
/// so re-running a snapshot always converges to the same state (idempotent reload).
/// </summary>
public sealed class KnowledgeStore : IKnowledgeStore
{
    private readonly ControlPlaneDbContext _db;
    private readonly TimeProvider _time;

    public KnowledgeStore(ControlPlaneDbContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public async Task<KnowledgeSnapshotInfo> ReplaceSnapshotAsync(
        IReadOnlyList<KnowledgeComponentRecord> components,
        IReadOnlyCollection<string>? componentTypeScope = null,
        CancellationToken cancellationToken = default)
    {
        var snapshot = new KnowledgeSnapshot
        {
            TakenAtUtc = _time.GetUtcNow().UtcDateTime,
            ComponentCount = components.Count,
        };

        // La transaction est ouverte par NOUS, et le plan de contrôle réessaie désormais les pannes
        // transitoires (#116). EF Core refuse cette combinaison telle quelle — et il a raison :
        // rejouer une transaction déjà entamée écrirait deux fois. On confie donc tout le bloc à la
        // stratégie d'exécution, qui le rejoue **depuis le début**, transaction comprise. Sans cela,
        // `run_metadata_snapshot` lèverait « the configured execution strategy does not support
        // user-initiated transactions » à chaque appel.
        var strategie = _db.Database.CreateExecutionStrategy();
        await strategie.ExecuteAsync(async () =>
        {
            await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);

            var toDelete = _db.KnowledgeComponents.AsQueryable();
            if (componentTypeScope is { Count: > 0 })
            {
                toDelete = toDelete.Where(c => componentTypeScope.Contains(c.ComponentType));
            }

            await toDelete.ExecuteDeleteAsync(cancellationToken);

            // Le suivi est remis à zéro entre deux tentatives : sans cela, un rejeu réinsérerait les
            // entités déjà attachées par la tentative précédente.
            _db.ChangeTracker.Clear();

            _db.KnowledgeSnapshots.Add(snapshot);
            _db.KnowledgeComponents.AddRange(components.Select(c => new KnowledgeComponent
            {
                SnapshotId = snapshot.Id,
                ComponentType = c.ComponentType,
                Name = c.Name,
                DisplayName = c.DisplayName,
                ParentTable = c.ParentTable,
                DataJson = c.DataJson,
            }));

            await _db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
        });

        return new KnowledgeSnapshotInfo(snapshot.Id, snapshot.TakenAtUtc, snapshot.ComponentCount);
    }

    public async Task<KnowledgeSnapshotInfo?> GetLatestSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var latest = await _db.KnowledgeSnapshots
            .OrderByDescending(s => s.TakenAtUtc)
            .FirstOrDefaultAsync(cancellationToken);

        return latest is null ? null : new KnowledgeSnapshotInfo(latest.Id, latest.TakenAtUtc, latest.ComponentCount);
    }

    public async Task<IReadOnlyList<KnowledgeSearchHit>> SearchAsync(
        KnowledgeSearchQuery query,
        CancellationToken cancellationToken = default)
    {
        var type = string.IsNullOrWhiteSpace(query.ComponentType) ? null : query.ComponentType.Trim().ToLowerInvariant();
        var parent = string.IsNullOrWhiteSpace(query.ParentTable) ? null : query.ParentTable.Trim().ToLowerInvariant();
        var text = string.IsNullOrWhiteSpace(query.Text) ? null : query.Text.Trim();
        var pattern = text is null
            ? null
            : $"%{text.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_")}%";
        var maxResults = Math.Clamp(query.MaxResults, 1, 200);

        // Raw SQL: the payload is jsonb (ILIKE needs the ::text cast) and the full-text match
        // uses the 'simple' config so logical names are not stemmed.
        //
        // `left(...)` before to_tsvector is not a micro-optimisation, it is a safety belt.
        // PostgreSQL refuses to build a tsvector over 1 048 575 bytes, and this expression is
        // evaluated ROW BY ROW at query time: a single oversized payload therefore fails the whole
        // search — every component type, for that tenant — with an error naming tsvector rather
        // than the row responsible. Proven in KnowledgeOversizedPayloadTests. Callers already cap
        // what they store, but the search must not depend on every writer behaving.
        //
        // The bound is 256 kB of INPUT, not of tsvector: a tsvector is larger than the text it
        // indexes (measured at ~1.23x on worst-case distinct short tokens, and a 1 MB cut still
        // overflowed). 256 kB leaves a wide margin under any content shape.
        //
        // Recall is not lost: ILIKE has no size limit and scans the WHOLE payload, so a match past
        // the window is still found — the tsvector branch only adds word-level matching on top.
        var components = _db.KnowledgeComponents
            .FromSqlInterpolated($"""
                SELECT * FROM ff_kn_component c
                WHERE ({type}::text IS NULL OR c."ComponentType" = {type}::text)
                  AND ({parent}::text IS NULL OR c."ParentTable" = {parent}::text)
                  AND ({text}::text IS NULL
                       OR c."Name" ILIKE {pattern}::text ESCAPE '\'
                       OR c."DisplayName" ILIKE {pattern}::text ESCAPE '\'
                       OR c."DataJson"::text ILIKE {pattern}::text ESCAPE '\'
                       OR to_tsvector('simple', left(c."DataJson"::text, 256000)) @@ plainto_tsquery('simple', {text}::text))
                ORDER BY c."ComponentType", c."Name"
                LIMIT {maxResults}
                """)
            .AsNoTracking();

        return await components
            .Select(c => new KnowledgeSearchHit(c.ComponentType, c.Name, c.DisplayName, c.ParentTable))
            .ToListAsync(cancellationToken);
    }

    public async Task<string?> GetComponentDefinitionAsync(
        string componentType,
        string name,
        string? parentTable = null,
        CancellationToken cancellationToken = default)
    {
        var type = componentType.Trim().ToLowerInvariant();
        var components = _db.KnowledgeComponents.AsNoTracking()
            .Where(c => c.ComponentType == type && c.Name == name);

        if (!string.IsNullOrWhiteSpace(parentTable))
        {
            var parent = parentTable.Trim().ToLowerInvariant();
            components = components.Where(c => c.ParentTable == parent);
        }

        return await components
            .OrderBy(c => c.ParentTable)
            .Select(c => c.DataJson)
            .FirstOrDefaultAsync(cancellationToken);
    }
}
