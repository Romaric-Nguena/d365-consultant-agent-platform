using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>Run lifecycle operations, scoped to the current tenant. Transitions enforce <see cref="RunStateMachine"/>.</summary>
public interface IRunLifecycleService
{
    /// <summary>Creates a run in <see cref="RunState.Analysis"/>. Throws <see cref="DuplicateActiveRunException"/> if the work item already has an active run.</summary>
    Task<Run> StartRunAsync(string workItemId, RunType type = RunType.Bug, string? summary = null, CancellationToken cancellationToken = default);

    Task<Run?> GetAsync(Guid runId, CancellationToken cancellationToken = default);

    /// <summary>Moves the run to <paramref name="target"/>. Throws <see cref="InvalidRunStateTransitionException"/> on illegal moves, <see cref="RunNotFoundException"/> when absent.</summary>
    Task<Run> TransitionAsync(Guid runId, RunState target, CancellationToken cancellationToken = default);
}
