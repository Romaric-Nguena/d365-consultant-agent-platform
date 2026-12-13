using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// Base de test pour <see cref="IWorkTracker"/> : tout lève par défaut, chaque test ne redéfinit que
/// ce qu'il exerce. Une méthode oubliée échoue bruyamment plutôt que de renvoyer un vide trompeur.
/// </summary>
public abstract class WorkTrackerStub : IWorkTracker
{
    public virtual Task<string> CloneOrUpdateRepoAsync(string repoUrl, string? branch = null, bool discardLocalChanges = true, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<IReadOnlyList<RepositoryFile>> ReadRepositoryFilesAsync(
        string repo, string branch, IReadOnlyCollection<string> extensions, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<WorkTrackerPullRequest> CreatePullRequestAsync(WorkTrackerPullRequestSpec spec, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<WorkTrackerWorkItemUpdate> UpdateWorkItemAsync(WorkTrackerWorkItemSpec spec, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<WorkTrackerWorkItem?> GetWorkItemAsync(string workItemId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}
