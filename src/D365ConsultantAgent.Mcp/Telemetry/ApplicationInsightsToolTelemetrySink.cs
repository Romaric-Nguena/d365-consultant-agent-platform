using D365ConsultantAgent.Core.Abstractions;
using Microsoft.ApplicationInsights;

namespace D365ConsultantAgent.Mcp.Telemetry;

/// <summary>
/// Émet chaque appel de tool comme un événement <c>mcp_tool_call</c> vers Application Insights
/// (F-901), avec la latence en métrique. Réutilise le <see cref="TelemetryClient"/> déjà câblé —
/// **aucune ressource payante nouvelle** — et passe donc par le même échantillonnage (frugal).
/// N'émet que des dimensions non sensibles : identifiants d'annuaire, jamais de secret.
/// </summary>
public sealed class ApplicationInsightsToolTelemetrySink : IToolTelemetrySink
{
    private readonly TelemetryClient _client;
    private readonly double _successSamplingPercentage;

    /// <param name="successSamplingPercentage">
    /// Part des appels **réussis** conservés (0–100, défaut 100). L'échantillonnage ne porte que sur
    /// le trafic nominal : refus et échecs sont **toujours** émis — ce sont eux qui informent
    /// (F-902). On échantillonne donc le bruit, jamais les anomalies.
    /// </param>
    public ApplicationInsightsToolTelemetrySink(TelemetryClient client, double successSamplingPercentage = 100)
    {
        _client = client;
        _successSamplingPercentage = Math.Clamp(successSamplingPercentage, 0, 100);
    }

    public void Record(ToolCallTelemetry telemetry)
    {
        if (telemetry.Outcome == ToolCallOutcome.Success
            && _successSamplingPercentage < 100
            && Random.Shared.NextDouble() * 100 >= _successSamplingPercentage)
        {
            return; // trafic nominal échantillonné ; les refus/échecs, eux, passent toujours
        }

        var properties = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["tool"] = telemetry.Tool,
            ["outcome"] = telemetry.Outcome.ToString(),
        };
        Add(properties, "tenant", telemetry.Tenant);
        Add(properties, "userId", telemetry.UserId);
        Add(properties, "appId", telemetry.AppId);
        Add(properties, "esnTenantId", telemetry.EntraTenantId);
        Add(properties, "runId", telemetry.RunId);
        Add(properties, "workItemId", telemetry.WorkItemId);

        _client.TrackEvent("mcp_tool_call", properties, new Dictionary<string, double> { ["latencyMs"] = telemetry.LatencyMs });
    }

    private static void Add(IDictionary<string, string> properties, string key, string? value)
    {
        if (!string.IsNullOrWhiteSpace(value))
        {
            properties[key] = value;
        }
    }
}
