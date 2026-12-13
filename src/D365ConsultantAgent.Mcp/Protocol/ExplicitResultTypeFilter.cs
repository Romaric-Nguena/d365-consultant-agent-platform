using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Protocol;

/// <summary>
/// Écrit explicitement <c>resultType: "complete"</c> sur la réponse à <c>tools/list</c>.
///
/// Pourquoi ce filtre existe : le SDK C# officiel laisse <see cref="Result.ResultType"/> à
/// <c>null</c> et l'omet du JSON, en documentant « absent ≡ complete ». Certains clients — Claude
/// Code entre autres — lisent la révision 2026-07-28 autrement : dès lors qu'un serveur l'annonce,
/// le champ devient obligatoire, et son absence invalide la réponse. Le client refuse alors tout le
/// catalogue avec « missing required resultType », et **plus aucun tool n'est appelable**.
///
/// Poser la valeur ne change rien pour les autres clients : "complete" est, mot pour mot, ce que
/// l'absence signifie déjà. C'est donc un no-op sémantique qui achète l'interopérabilité — la
/// lecture stricte est satisfaite, la lecture permissive lit la valeur qu'elle aurait supposée.
///
/// À supprimer le jour où le SDK émettra le champ lui-même : ce filtre n'a aucune valeur métier.
/// </summary>
public static class ExplicitResultTypeFilter
{
    /// <summary>La valeur que l'absence du champ signifie déjà, rendue explicite.</summary>
    public const string Complete = "complete";

    /// <summary>
    /// Enregistré **inconditionnellement**, contrairement au filtre de
    /// <see cref="Tools.LocalWorkToolGate"/> qui ne s'active que sur un hôte sans git : le runner
    /// local parle aux mêmes clients et se ferait refuser de la même façon.
    /// </summary>
    public static McpRequestFilter<ListToolsRequestParams, ListToolsResult> CreateListFilter() =>
        next => async (context, cancellationToken) =>
        {
            var result = await next(context, cancellationToken);
            result.ResultType ??= Complete;
            return result;
        };
}
