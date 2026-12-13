using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace D365ConsultantAgent.ControlPlane.Services;

public sealed class RunLifecycleService : IRunLifecycleService
{
    private readonly ControlPlaneDbContext _db;
    private readonly TimeProvider _time;

    public RunLifecycleService(ControlPlaneDbContext db, TimeProvider time)
    {
        _db = db;
        _time = time;
    }

    public async Task<Run> StartRunAsync(
        string workItemId,
        RunType type = RunType.Bug,
        string? summary = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(workItemId);
        workItemId = workItemId.Trim();
        if (workItemId.Length > 64)
        {
            throw new ArgumentException("Work item id must not exceed 64 characters.", nameof(workItemId));
        }

        var active = await _db.Runs.FirstOrDefaultAsync(
            r => r.WorkItemId == workItemId && r.State != RunState.Closed && r.State != RunState.Escalated,
            cancellationToken);
        if (active is not null)
        {
            throw new DuplicateActiveRunException(workItemId, active.Id, active.State);
        }

        var now = _time.GetUtcNow().UtcDateTime;
        var run = new Run
        {
            WorkItemId = workItemId,
            Type = type,
            State = RunState.Analysis,
            Summary = summary,
            CreatedAtUtc = now,
            UpdatedAtUtc = now,
        };

        _db.Runs.Add(run);
        await _db.SaveChangesAsync(cancellationToken);
        return run;
    }

    public Task<Run?> GetAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        return _db.Runs.FirstOrDefaultAsync(r => r.Id == runId, cancellationToken);
    }

    public async Task<Run> TransitionAsync(Guid runId, RunState target, CancellationToken cancellationToken = default)
    {
        var run = await _db.Runs.FirstOrDefaultAsync(r => r.Id == runId, cancellationToken)
            ?? throw new RunNotFoundException(runId);

        RunStateMachine.EnsureTransition(run.State, target);

        run.State = target;
        run.UpdatedAtUtc = _time.GetUtcNow().UtcDateTime;
        if (RunStateMachine.IsTerminal(target))
        {
            run.ClosedAtUtc = run.UpdatedAtUtc;
        }

        await _db.SaveChangesAsync(cancellationToken);
        return run;
    }
}
