using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// Une copie de travail déjà là, sur un chemin donné. C'est le cas mono-client historique
/// (<c>D365ConsultantAgent:Snapshots:RepoPath</c>) — et, dans les tests, un dossier temporaire.
/// </summary>
internal sealed class LocalWorkspace(string repoPath) : ISnapshotWorkspace
{
    public bool Enabled => !string.IsNullOrWhiteSpace(repoPath);

    public Task<string> GetWorkingCopyAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(repoPath);
}
