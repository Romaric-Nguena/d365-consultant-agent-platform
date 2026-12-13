namespace D365ConsultantAgent.Jobs;

/// <summary>
/// Git snapshot settings (D365ConsultantAgent:Snapshots). Snapshots are disabled when RepoPath is empty
/// (local dev without a customizations repo).
/// </summary>
public sealed class SnapshotOptions
{
    public const string SectionName = "D365ConsultantAgent:Snapshots";

    /// <summary>Local working copy of the client customizations repo (must be a git repository).</summary>
    public string? RepoPath { get; set; }

    /// <summary>pac CLI executable. Defaults to %LOCALAPPDATA%\Microsoft\PowerAppsCLI\pac.cmd, then 'pac' on PATH.</summary>
    public string? PacExecutable { get; set; }
}
