using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.Jobs;

/// <summary>
/// Parses Solution Checker SARIF results and computes the threshold-based verdict:
/// any issue at a blocking severity (critical/high by default) blocks the delivery.
/// </summary>
public static class CheckerReportParser
{
    public static readonly IReadOnlySet<string> DefaultBlockingSeverities =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Critical", "High" };

    public static (IReadOnlyDictionary<string, int> CountsBySeverity, IReadOnlyList<SolutionCheckIssue> Issues) Parse(string sarifJson)
    {
        using var document = JsonDocument.Parse(sarifJson);

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var issues = new List<SolutionCheckIssue>();

        if (!document.RootElement.TryGetProperty("runs", out var runs))
        {
            return (counts, issues);
        }

        foreach (var run in runs.EnumerateArray())
        {
            if (!run.TryGetProperty("results", out var results))
            {
                continue;
            }

            foreach (var result in results.EnumerateArray())
            {
                var ruleId = result.TryGetProperty("ruleId", out var r) ? r.GetString() ?? "unknown" : "unknown";
                var message = result.TryGetProperty("message", out var m) && m.TryGetProperty("text", out var t)
                    ? t.GetString() ?? string.Empty
                    : string.Empty;
                var severity = ReadSeverity(result);

                counts[severity] = counts.GetValueOrDefault(severity) + 1;
                issues.Add(new SolutionCheckIssue(ruleId, severity, message));
            }
        }

        return (counts, issues);
    }

    public static bool IsBlocking(IReadOnlyDictionary<string, int> countsBySeverity, IReadOnlySet<string>? blockingSeverities = null)
    {
        var blocking = blockingSeverities ?? DefaultBlockingSeverities;
        return countsBySeverity.Any(kv => blocking.Contains(kv.Key) && kv.Value > 0);
    }

    private static string ReadSeverity(JsonElement result)
    {
        // The checker puts its own severity scale in properties.severity; SARIF level is a fallback.
        if (result.TryGetProperty("properties", out var properties)
            && properties.TryGetProperty("severity", out var severity)
            && severity.ValueKind == JsonValueKind.String)
        {
            return severity.GetString()!;
        }

        if (result.TryGetProperty("level", out var level) && level.ValueKind == JsonValueKind.String)
        {
            return level.GetString() switch
            {
                "error" => "High",
                "warning" => "Medium",
                _ => "Informational",
            };
        }

        return "Informational";
    }
}
