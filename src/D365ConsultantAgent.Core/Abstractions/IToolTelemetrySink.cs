namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>Issue d'un appel de tool, du point de vue de la télémétrie (F-901).</summary>
public enum ToolCallOutcome
{
    /// <summary>Le tool a répondu sans erreur.</summary>
    Success,

    /// <summary>Refus **de gouvernance** (gate I2, suspension, habilitation) — une <c>McpException</c>.</summary>
    Refused,

    /// <summary>Échec d'exécution (résultat en erreur ou exception non prévue).</summary>
    Error,
}

/// <summary>
/// Un événement de télémétrie par appel de tool (F-901). Dimensions **corrélables** de bout en
/// bout : l'ESN (annuaire Entra), le client (schéma tenant), le ticket et le run — de quoi relier
/// un appel à sa facturation et à son parcours, sans jamais transporter de secret.
/// </summary>
public sealed record ToolCallTelemetry(
    string Tool,
    string? Tenant,
    string? UserId,
    string? AppId,
    string? UserName,
    string? EntraTenantId,
    string? RunId,
    string? WorkItemId,
    ToolCallOutcome Outcome,
    long LatencyMs);

/// <summary>
/// Puits de télémétrie des appels de tools (F-901). Une seule responsabilité : **émettre** un
/// événement par appel. L'implémentation par défaut ne fait rien (aucune ressource requise en
/// dev) ; en production, un puits Application Insights l'échantillonne (cadrage §7.7). Découplé
/// derrière une interface pour rester testable et n'imposer aucune dépendance au domaine.
/// </summary>
public interface IToolTelemetrySink
{
    void Record(ToolCallTelemetry telemetry);
}

/// <summary>Puits par défaut : ne fait rien. Aucune télémétrie tant qu'aucun exporteur n'est câblé.</summary>
public sealed class NullToolTelemetrySink : IToolTelemetrySink
{
    public void Record(ToolCallTelemetry telemetry)
    {
    }
}
