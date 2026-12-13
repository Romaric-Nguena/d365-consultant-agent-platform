using System.Text.Json.Nodes;
using D365ConsultantAgent.Core.Abstractions;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Protocol;

/// <summary>
/// Écrit dans le <c>_meta</c> de chaque réponse de tool <b>quel client vient de répondre</b> (#125).
///
/// <para><b>Le défaut, vécu le 21/08/2026.</b> Après une expiration de jeton, une reconnexion a
/// rattaché la session à un connecteur pointant sur un <b>autre tenant</b>. Les deux environnements
/// portaient le même nom convivial, « Dev One » : à l'œil, rien ne les distinguait. Les écritures
/// étaient protégées — un run appartient à un tenant, et le serveur a répondu que ce run
/// « does not exist in the current tenant ». <b>Mais la lecture, non</b> : un tool de lecture appelé
/// sur le mauvais connecteur répond normalement, avec les données d'un autre client. On lit le
/// modèle du client A en croyant être chez B, et rien ne le dit.</para>
///
/// <para><b>Le tenant, et rien d'autre — c'est délibéré.</b> Une première version joignait aussi
/// l'URL Dataverse. Elle se lit par <c>ICurrentTenantConnectionSource</c>, dont
/// <c>GetConnectionsJson()</c> fait une requête <b>synchrone en base</b> : un aller-retour à chaque
/// appel de tool, pour une information cosmétique. Disproportionné, et ça cassait les appels. Le
/// schéma du tenant, lui, est déjà en mémoire et suffit — c'est exactement ce qui distinguait les
/// deux environnements le 21/08 (<c>dev</c> contre <c>client 4</c>). L'identité complète —
/// <c>organizationId</c> et URL — reste disponible par <c>get_environment_info</c>.</para>
///
/// <para><b>Portée honnête.</b> Le <c>_meta</c> est transporté par le protocole ; qu'un client donné
/// le présente au modèle ne dépend pas de nous. Il vaut donc surtout comme trace — dans la
/// transcription et pour tout client qui l'exploite — et ne remplace pas la consigne de rappeler
/// <c>get_environment_info</c> après une reconnexion, documentée dans
/// <c>clients/claude-code/README.md</c>. Deux barrières valent mieux qu'une, ici comme ailleurs.</para>
/// </summary>
public static class EnvironmentStampFilter
{
    /// <summary>Clé du bloc, préfixée : le <c>_meta</c> est un espace partagé avec le protocole.</summary>
    public const string MetaKey = "d365agent/environment";

    public static McpRequestFilter<CallToolRequestParams, CallToolResult> CreateFilter() =>
        next => async (context, cancellationToken) =>
        {
            var result = await next(context, cancellationToken);
            if (result is null)
            {
                return result!;
            }

            try
            {
                // Y compris sur un résultat d'erreur, et surtout : « ça a échoué » et « ça a échoué
                // CHEZ QUI » ne se diagnostiquent pas de la même façon.
                var tenant = (context.Services?.GetService(typeof(ITenantContext)) as ITenantContext)
                    ?.TenantSchema;

                if (!string.IsNullOrWhiteSpace(tenant))
                {
                    (result.Meta ??= [])[MetaKey] = new JsonObject { ["tenant"] = tenant };
                }
            }
            catch
            {
                // Un tampon est cosmétique : il ne fait jamais échouer l'appel qu'il annote. Ce
                // filtre est le plus extérieur de la chaîne — y laisser passer une exception
                // court-circuiterait la traduction des erreurs faite en dessous, et le consultant
                // ne verrait plus qu'un « An error occurred invoking 'x' » sans cause.
            }

            return result;
        };
}
