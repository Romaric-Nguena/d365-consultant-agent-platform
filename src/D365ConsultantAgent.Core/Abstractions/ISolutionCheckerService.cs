namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>One issue reported by the Solution Checker.</summary>
public sealed record SolutionCheckIssue(string RuleId, string Severity, string Message);

/// <summary>
/// Structured checker outcome: verdict is threshold-based (critical/high = blocking,
/// cadrage F-107), the full report is archived as an artifact.
/// </summary>
public sealed record SolutionCheckResult(
    string SolutionUniqueName,
    string Verdict,
    bool Blocking,
    IReadOnlyDictionary<string, int> IssueCountsBySeverity,
    IReadOnlyList<SolutionCheckIssue> TopIssues,
    string ReportArtifactRef)
{
    public const string VerdictPass = "pass";
    public const string VerdictBlocked = "blocked";
}

/// <summary>Runs the Power Apps Solution Checker on the run's FIX solution.</summary>
public interface ISolutionCheckerService
{
    Task<SolutionCheckResult> RunCheckAsync(Guid runId, CancellationToken cancellationToken = default);
}
