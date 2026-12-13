using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Dataverse;

/// <summary>
/// Post-promotion closure (F-302): verify → archive → delete the FIX container → release
/// locks → close the run. Deletion is narrowly guarded: only the run's own FIX (FIX_ prefix,
/// unmanaged — gateway guard), and only when every FIX component exists in the release
/// solution. The run walks the LEGAL path of the state machine to Closed — driving the
/// intermediate states from the approval tools remains the F-006 orchestration debt.
/// </summary>
public sealed class RunClosureService : IRunClosureService
{
    private static readonly RunState[] ClosurePath =
        [RunState.Analysis, RunState.AwaitingG1, RunState.Implementation, RunState.Quality, RunState.AwaitingG2, RunState.Closed];

    private readonly IRunLifecycleService _runs;
    private readonly IComponentLockService _locks;
    private readonly IDataverseGateway _dataverse;
    private readonly IArtifactStore _artifacts;

    public RunClosureService(
        IRunLifecycleService runs,
        IComponentLockService locks,
        IDataverseGateway dataverse,
        IArtifactStore artifacts)
    {
        _runs = runs;
        _locks = locks;
        _dataverse = dataverse;
        _artifacts = artifacts;
    }

    public async Task<RunClosureResult> CloseAsync(
        Guid runId, string releaseSolutionUniqueName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(releaseSolutionUniqueName);

        var run = await _runs.GetAsync(runId, cancellationToken) ?? throw new RunNotFoundException(runId);
        var fix = run.FixSolutionUniqueName
            ?? throw new InvalidOperationException($"Run '{runId}' has no FIX solution: nothing to close.");

        if (!fix.StartsWith("FIX_", StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"'{fix}' is not a FIX container (FIX_ prefix expected): closure only ever deletes the run's own FIX.");
        }

        if (string.Equals(fix, releaseSolutionUniqueName, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("The release solution must differ from the FIX container.");
        }

        if (Array.IndexOf(ClosurePath, run.State) < 0)
        {
            throw new InvalidOperationException(
                $"Run '{runId}' is in state {run.State}: only active runs can be closed.");
        }

        // 1. Verification: every FIX component must have joined the release solution.
        var fixComponents = await _dataverse.GetSolutionComponentsAsync(fix, cancellationToken);
        var releaseKeys = (await _dataverse.GetSolutionComponentsAsync(releaseSolutionUniqueName, cancellationToken))
            .Select(c => (c.ComponentType, c.ObjectId))
            .ToHashSet();
        var missing = fixComponents
            .Where(c => !releaseKeys.Contains((c.ComponentType, c.ObjectId)))
            .Select(c => $"type {c.ComponentType}: {c.ObjectId}")
            .ToList();
        if (missing.Count > 0)
        {
            throw new PromotionIncompleteException(fix, releaseSolutionUniqueName, missing);
        }

        // 2. Archive the final FIX export before dropping the container.
        var zip = await _dataverse.ExportSolutionAsync(fix, cancellationToken);
        using var stream = new MemoryStream(zip);
        var archiveRef = await _artifacts.SaveAsync(
            new ArtifactLocation(run.WorkItemId, run.Id, "fix-final.zip"), stream, "application/zip", cancellationToken);

        // 3. Delete the container (components survive — platform behavior for unmanaged).
        await _dataverse.DeleteSolutionAsync(fix, cancellationToken);

        // 4. Locks, then 5. legal walk to Closed.
        var released = await _locks.ReleaseAsync(run.Id, cancellationToken);
        for (var i = Array.IndexOf(ClosurePath, run.State) + 1; i < ClosurePath.Length; i++)
        {
            run = await _runs.TransitionAsync(run.Id, ClosurePath[i], cancellationToken);
        }

        return new RunClosureResult(
            fix, releaseSolutionUniqueName, fixComponents.Count, archiveRef, FixDeleted: true, released, run.State.ToString());
    }
}
