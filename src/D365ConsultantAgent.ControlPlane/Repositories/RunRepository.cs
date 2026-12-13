using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace D365ConsultantAgent.ControlPlane.Repositories;

public sealed class RunRepository : IRunRepository
{
    private readonly ControlPlaneDbContext _db;

    public RunRepository(ControlPlaneDbContext db)
    {
        _db = db;
    }

    public async Task<Run> AddAsync(Run run, CancellationToken cancellationToken = default)
    {
        _db.Runs.Add(run);
        await _db.SaveChangesAsync(cancellationToken);
        return run;
    }

    public Task<Run?> GetAsync(Guid id, CancellationToken cancellationToken = default)
    {
        return _db.Runs.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);
    }

    public async Task<IReadOnlyList<Run>> ListAsync(RunState? state = null, CancellationToken cancellationToken = default)
    {
        var query = _db.Runs.AsNoTracking();
        if (state is not null)
        {
            query = query.Where(r => r.State == state);
        }

        return await query.OrderBy(r => r.CreatedAtUtc).ToListAsync(cancellationToken);
    }

    public async Task UpdateAsync(Run run, CancellationToken cancellationToken = default)
    {
        run.UpdatedAtUtc = DateTime.UtcNow;
        _db.Runs.Update(run);
        await _db.SaveChangesAsync(cancellationToken);
    }

    public async Task DeleteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var run = await _db.Runs.FirstOrDefaultAsync(r => r.Id == id, cancellationToken);
        if (run is null)
        {
            return;
        }

        _db.Runs.Remove(run);
        await _db.SaveChangesAsync(cancellationToken);
    }
}
