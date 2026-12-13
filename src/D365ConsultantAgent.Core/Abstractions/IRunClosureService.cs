namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>
/// Post-promotion closure of a run (cadrage §5 étape « post-promotion », F-302): after the
/// consultant promoted the FIX content into the release solution (out of agent scope), the
/// agent verifies every FIX component joined the release, archives the final FIX export,
/// deletes the FIX CONTAINER (unmanaged — components survive by design), releases the run's
/// locks and closes the run.
/// </summary>
public interface IRunClosureService
{
    Task<RunClosureResult> CloseAsync(Guid runId, string releaseSolutionUniqueName, CancellationToken cancellationToken = default);
}

/// <summary>Outcome of a post-promotion closure.</summary>
public sealed record RunClosureResult(
    string FixSolutionUniqueName,
    string ReleaseSolutionUniqueName,
    int ComponentsVerified,
    string FinalExportArtifactRef,
    bool FixDeleted,
    int LocksReleased,
    string RunState);

/// <summary>Raised when FIX components are missing from the release solution — nothing is deleted.</summary>
public sealed class PromotionIncompleteException : InvalidOperationException
{
    public PromotionIncompleteException(string fixSolution, string releaseSolution, IReadOnlyList<string> missing)
        : base($"Closure refused: {missing.Count} component(s) of '{fixSolution}' are missing from the release solution " +
               $"'{releaseSolution}' — {string.Join("; ", missing)}. Promote them first; the FIX container was NOT deleted.")
    {
        Missing = missing;
    }

    public IReadOnlyList<string> Missing { get; }
}
