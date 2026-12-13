using System.Diagnostics;
using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Telemetry;

/// <summary>
/// Télémétrie des appels de tools (F-901), posée comme filtre <c>tools/call</c> sur chaque
/// transport. Mesure la latence, classe l'issue (succès / refus de gouvernance / échec) et émet
/// **un événement par appel** au <see cref="IToolTelemetrySink"/>. Enregistré en **filtre
/// extérieur** (le plus englobant) pour observer aussi les refus de la gate d'écriture, qui lèvent
/// une <see cref="McpException"/> avant même que le tool ne s'exécute — c'est ce qui donne à F-902
/// (signaux de sécurité) ses accès refusés.
///
/// Comme les compteurs d'usage (ADR-008), l'identité et le tenant sont lus du **contexte ambiant**
/// de la requête, jamais passés en argument — impossible à oublier sur un appel.
/// </summary>
public static class ToolTelemetryFilter
{
    public static McpRequestFilter<CallToolRequestParams, CallToolResult> CreateFilter()
    {
        return next => async (context, cancellationToken) =>
        {
            var started = Stopwatch.GetTimestamp();
            var outcome = ToolCallOutcome.Success;
            try
            {
                var result = await next(context, cancellationToken);
                if (result?.IsError == true)
                {
                    outcome = ToolCallOutcome.Error;
                }

                // On rend ce que le pipeline a rendu, tel quel : fabriquer un résultat de
                // substitution ferait dire à la télémétrie autre chose que ce qui s'est passé.
                return result!;
            }
            catch (McpException ex)
            {
                // Refus de gouvernance (gate I2, suspension, habilitation) : compté comme tel.
                outcome = ToolCallOutcome.Refused;

                // ...et **rendu comme résultat d'erreur**, non relancé (#115). Une exception qui
                // remonte jusqu'à la bibliothèque MCP y est journalisée
                // « "<tool>" threw an unhandled exception » au niveau **Error** — or un refus est le
                // produit qui FONCTIONNE. Le journal du conteneur se remplissait donc d'erreurs qui
                // n'en sont pas, au point de noyer les vraies : c'est ce qui a failli masquer la
                // cause du 500 de #116 pendant la campagne du 18/08.
                //
                // Le protocole prévoit exactement cette distinction : `isError` porte l'échec d'un
                // tool, l'exception porte l'échec du serveur. Le client voit le même message, sans
                // le préfixe « An error occurred invoking 'x' » que la bibliothèque ajoutait.
                return new CallToolResult
                {
                    IsError = true,
                    Content = [new TextContentBlock { Text = ex.Message }],
                };
            }
            catch (OperationCanceledException)
            {
                // Une annulation n'est pas une panne : on ne l'habille pas d'un diagnostic.
                outcome = ToolCallOutcome.Error;
                throw;
            }
            catch (Exception ex)
            {
                // Le classement d'abord — une panne traduite reste une panne, jamais un refus.
                outcome = ToolCallOutcome.Error;

                // Sans cette traduction, le client MCP n'affiche que « An error occurred invoking
                // 'x' » et la cause reste dans la sortie d'erreur du serveur, que le consultant ne
                // voit pas. Constaté le 30/07 sur le parcours runner : une base de contrôle
                // injoignable et une table absente rendaient le même message opaque (#60).
                throw new McpException(ToolFailure.Describe(ex));
            }
            finally
            {
                Emit(context, outcome, Stopwatch.GetElapsedTime(started));
            }
        };
    }

    private static void Emit(RequestContext<CallToolRequestParams> context, ToolCallOutcome outcome, TimeSpan elapsed)
    {
        if (context.Services is not { } services
            || services.GetService(typeof(IToolTelemetrySink)) is not IToolTelemetrySink sink)
        {
            return;
        }

        var caller = services.GetService(typeof(ICallerContext)) as ICallerContext;
        var tenant = (services.GetService(typeof(ITenantContext)) as ITenantContext)?.TenantSchema;
        var args = context.Params?.Arguments;

        sink.Record(new ToolCallTelemetry(
            Tool: context.Params?.Name ?? "(unknown)",
            Tenant: string.IsNullOrWhiteSpace(tenant) ? null : tenant,
            UserId: caller?.UserId,
            AppId: caller?.AppId,
            UserName: caller?.UserName,
            EntraTenantId: caller?.EntraTenantId,
            RunId: GetStringArgument(args, "runId"),
            WorkItemId: GetStringArgument(args, "workItemId"),
            Outcome: outcome,
            LatencyMs: (long)elapsed.TotalMilliseconds));
    }

    private static string? GetStringArgument(IDictionary<string, JsonElement>? arguments, string name) =>
        arguments is not null && arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
