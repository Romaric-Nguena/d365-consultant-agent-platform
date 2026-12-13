namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>Outcome of a FIX solution creation.</summary>
public sealed record FixSolutionResult(
    Guid SolutionId,
    string UniqueName,
    string PublisherUniqueName,
    string Prefix,
    string Version);

/// <summary>
/// Creates the FIX container solution of a run (cadrage §8.1): naming
/// FIX_&lt;prefix&gt;_&lt;workItem&gt;_&lt;slug&gt;, publisher chosen from the client whitelist
/// (default from the profile), Dataverse default publisher forbidden (invariant I8).
/// </summary>
public interface IFixSolutionService
{
    /// <summary>
    /// Creates the FIX solution for the run. <paramref name="publisherUniqueName"/> defaults to
    /// the client profile's default publisher; whitelist and I8 are enforced server-side.
    /// </summary>
    Task<FixSolutionResult> CreateFixSolutionAsync(
        Guid runId,
        string slug,
        string? publisherUniqueName = null,
        CancellationToken cancellationToken = default);
}
