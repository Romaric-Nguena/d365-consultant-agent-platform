using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.Mcp.Security;

/// <summary>
/// Enregistre les **refus d'accès** au serveur MCP (F-902) : toute réponse 401/403 sur un chemin
/// <c>/mcp</c> est journalisée dans <c>public.ff_access_denied</c>. Posé en middleware **extérieur**
/// (avant l'authentification) pour observer le **statut final** de la requête. Il n'altère jamais la
/// réponse — il l'observe. L'identité (si le jeton était présent mais insuffisant, cas du 403) est
/// lue du contexte ambiant, exactement comme la télémétrie des tools.
/// </summary>
public sealed class AccessDenialMiddleware
{
    private readonly RequestDelegate _next;

    public AccessDenialMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context, AccessDenialLog log, RequestCallerContext caller)
    {
        await _next(context);

        if (context.Response.StatusCode is StatusCodes.Status401Unauthorized or StatusCodes.Status403Forbidden
            && context.Request.Path.StartsWithSegments("/mcp"))
        {
            var reason = context.Response.StatusCode == StatusCodes.Status401Unauthorized
                ? "unauthenticated"
                : "forbidden";
            try
            {
                await log.RecordAsync(
                    context.Response.StatusCode,
                    reason,
                    identity: caller.UserId,
                    appId: caller.AppId,
                    esnTenantId: caller.EntraTenantId,
                    path: context.Request.Path.Value ?? "/mcp",
                    context.RequestAborted);
            }
            catch (OperationCanceledException)
            {
                // Le client a coupé : ne pas transformer un refus en erreur serveur.
            }
        }
    }
}
