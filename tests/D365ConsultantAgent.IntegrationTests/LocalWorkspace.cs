using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>Une copie de travail deja la, sur un chemin donne (cas mono-client historique).</summary>
internal sealed class LocalWorkspace(string repoPath) : ISnapshotWorkspace
{
    public bool Enabled => !string.IsNullOrWhiteSpace(repoPath);

    public Task<string> GetWorkingCopyAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(repoPath);
}
