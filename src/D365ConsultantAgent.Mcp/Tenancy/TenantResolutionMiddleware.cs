using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.Core.Abstractions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Primitives;

namespace D365ConsultantAgent.Mcp.Tenancy;

/// <summary>
/// Résolution du tenant, par ordre de précédence :
/// <list type="number">
/// <item><b>chemin d'URL <c>/mcp/{esnId}/{envCode}</c></b> (F-805/F-1003, ADR-015) — le sélecteur
/// **durable** : l'ID court de l'ESN et le code d'env sont dans l'URL. <b>Le chemin sélectionne, le
/// rattachement autorise</b> : l'identité (<c>oid</c>) ou le connecteur (<c>appId</c>) de l'appelant
/// doit être **rattaché à cet env**, sinon 403 ; un couple ESN/env inconnu → 404 (on ne révèle pas son
/// existence). Le <c>tid</c> → ESN (ADR-013) reste une voie **fédérée optionnelle**
/// (<c>D365ConsultantAgent:Federated:Enabled</c>), jamais le défaut.</item>
/// <item>en-tête <c>X-D365ConsultantAgent-Tenant</c> (dev / VS Code) ;</item>
/// <item>l'identité de l'appelant (oid) — un testeur nominatif ;</item>
/// <item>le connecteur (appId) — **intérim** F-701, un connecteur dédié à un env ;</item>
/// <item>sinon <c>D365ConsultantAgent:DefaultTenant</c>.</item>
/// </list>
/// La tenancy par chemin est **additive** : elle ne s'active que pour <c>/mcp/{esn}/{env}</c> ; le
/// flux <c>/mcp</c> historique (intérim appId) reste inchangé — zéro régression. Un nom invalide →
/// 400 structuré, jamais d'exception.
/// </summary>
public sealed class TenantResolutionMiddleware
{
    public const string TenantHeaderName = "X-D365ConsultantAgent-Tenant";

    private readonly RequestDelegate _next;

    public TenantResolutionMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(
        HttpContext context,
        RequestTenantContext tenantContext,
        RequestCallerContext caller,
        IdentityTenantMap identityMap,
        EsnRegistry esns,
        IConfiguration configuration)
    {
        // (1) Tenancy par le chemin — prime sur tout le reste (F-805).
        if (TryParseMcpPath(context.Request.Path, out var esnSlug, out var env))
        {
            if (!await ResolveFromPathAsync(context, tenantContext, caller, esns, identityMap, configuration, esnSlug, env))
            {
                return; // réponse (401 défi / 403 / 404) déjà écrite
            }

            // Le handler MCP est monté sur "/mcp" : on réécrit le chemin pour qu'il traite la requête.
            context.Request.Path = "/mcp";
            await _next(context);
            return;
        }

        // (1b) Endpoints du runner consultant, `/runner/{esnId}/{envCode}/…` (ADR-016). Même
        // sélecteur et **même habilitation** que le connecteur MCP — c'est tout l'intérêt : le
        // runner n'introduit pas une seconde façon d'autoriser, il réutilise celle d'ADR-015.
        // Contrairement au cas ci-dessus, le chemin n'est **pas** réécrit : le routage doit voir la
        // ressource demandée.
        if (TryParseRunnerPath(context.Request.Path, out esnSlug, out env))
        {
            if (!await ResolveFromPathAsync(context, tenantContext, caller, esns, identityMap, configuration, esnSlug, env))
            {
                return; // réponse (401 défi / 403 / 404) déjà écrite
            }

            await _next(context);
            return;
        }

        // Les sondes de diagnostic ne visent aucun tenant : les soumettre à la résolution les
        // rendrait inutilisables au moment précis où elles servent. `/whoami` en particulier
        // existe pour répondre « pourquoi suis-je refusé ? » — le refuser serait absurde.
        if (context.Request.Path.StartsWithSegments("/healthz")
            || context.Request.Path.StartsWithSegments("/whoami"))
        {
            await _next(context);
            return;
        }

        // (2..5) Résolution historique.
        //
        // ⚠️ CONTOURNEMENT CORRIGÉ LE 30/07/2026 (#63). L'en-tête était pris AU MOT : n'importe quel
        // appelant authentifié — donc quiconque obtient un jeton `mcp:tools` — pouvait nommer le
        // schéma d'un autre client et être servi. Éprouvé en réel : une identité rattachée à AUCUN
        // environnement a lu l'environnement Dataverse d'un client en posant un seul en-tête. Cela
        // annulait le modèle d'ADR-015, que le chemin d'URL applique pourtant correctement.
        //
        // La règle est désormais la même partout : **l'en-tête ne peut que DÉSIGNER un tenant auquel
        // l'appelant a déjà droit**, il n'en donne aucun. Un appelant sans identité (DevAuth, poste
        // local) le garde tel quel — c'est son usage d'origine, et il n'y a alors aucun droit à
        // contourner.
        // Depuis #80, une identite peut servir plusieurs clients : on raisonne donc sur la LISTE de
        // ses rattachements, pas sur « son » tenant.
        var attaches = await identityMap.ListTenantsAsync(caller.UserId, context.RequestAborted);
        if (attaches.Count == 0)
        {
            attaches = await identityMap.ListTenantsAsync(caller.AppId, context.RequestAborted);
        }

        var authenticated = context.User?.Identity?.IsAuthenticated == true;

        string tenant;
        if (context.Request.Headers.TryGetValue(TenantHeaderName, out StringValues values) && values.Count > 0)
        {
            tenant = values[0]!;
            if (authenticated && !attaches.Contains(tenant, StringComparer.Ordinal))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "forbidden",
                    message = "Caller is not entitled to this environment.",
                });
                return;
            }
        }
        else if (attaches.Count == 1)
        {
            tenant = attaches[0];
        }
        else if (attaches.Count > 1)
        {
            // Plusieurs clients et aucune designation : choisir a la place de l'appelant le
            // servirait sur un client AU HASARD, sans erreur — la pire des issues, et exactement la
            // forme de defaut que ce correctif repare. On refuse en nommant les environnements et la
            // facon d'en designer un.
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsJsonAsync(new
            {
                error = "ambiguous_environment",
                message = "This identity is attached to several environments: name the one you mean "
                    + "through the /mcp/{esnId}/{envCode} path, or through the X-D365ConsultantAgent-Tenant header.",
                environments = attaches,
            });
            return;
        }
        else if (authenticated)
        {
            // Retomber sur le tenant d'instance pour un appelant authentifié mais NON rattaché
            // servirait le client par défaut à quelqu'un qui n'y a pas droit. Le repli reste
            // légitime sans identité (développement local), jamais avec.
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new
            {
                error = "forbidden",
                message = "Caller is not attached to any environment.",
            });
            return;
        }
        else
        {
            tenant = configuration["D365ConsultantAgent:DefaultTenant"] ?? "local";
        }

        if (!Validate(context, tenant, out var error))
        {
            await context.Response.WriteAsJsonAsync(new { error = "invalid_tenant", message = error });
            return;
        }

        tenantContext.TenantSchema = tenant;
        await _next(context);
    }

    /// <summary>Extrait <c>{esn}</c> et <c>{env}</c> d'un chemin <c>/mcp/{esn}/{env}</c> (exactement 2 segments).</summary>
    private static bool TryParseMcpPath(PathString path, out string esn, out string env)
    {
        esn = env = string.Empty;
        if (!path.StartsWithSegments("/mcp", out var rest) || !rest.HasValue)
        {
            return false;
        }

        var segments = rest.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length != 2)
        {
            return false;
        }

        esn = segments[0];
        env = segments[1];
        return true;
    }

    /// <summary>
    /// <c>/runner/{esnId}/{envCode}/…</c> — les endpoints que le runner consultant appelle à la
    /// place d'une connexion directe à la base de contrôle (ADR-016). Au moins trois segments : les
    /// deux du sélecteur, plus la ressource. Sans ressource, on laisse passer à la résolution
    /// historique, qui finira en 404 de routage.
    /// </summary>
    private static bool TryParseRunnerPath(PathString path, out string esn, out string env)
    {
        esn = env = string.Empty;
        if (!path.StartsWithSegments("/runner", out var rest) || !rest.HasValue)
        {
            return false;
        }

        var segments = rest.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 3)
        {
            return false;
        }

        esn = segments[0];
        env = segments[1];
        return true;
    }

    /// <summary>
    /// Le chemin <c>/mcp/{esnId}/{envCode}</c> **sélectionne** l'env ; le **rattachement** autorise
    /// (F-1003, ADR-015). L'ID court de l'ESN + le code d'env résolvent le schéma (sinon **404**, on
    /// ne révèle rien). L'appelant est autorisé si son identité (<c>oid</c>) **ou** son connecteur
    /// (<c>appId</c>) est **rattaché à cet env** (<see cref="IdentityTenantMap"/>) ; sinon **403**. Le
    /// mode **fédéré** (<c>tid</c> → ESN d'ADR-013) reste une voie d'autorisation **optionnelle**,
    /// activable par <c>D365ConsultantAgent:Federated:Enabled</c> — jamais le défaut.
    /// </summary>
    private static async Task<bool> ResolveFromPathAsync(
        HttpContext context, RequestTenantContext tenantContext, RequestCallerContext caller,
        EsnRegistry esns, IdentityTenantMap identityMap, IConfiguration configuration,
        string esnIdRaw, string envCodeRaw)
    {
        var ct = context.RequestAborted;

        // {esnId} = l'ID court (entier) ; {envCode} normalisé. Toute forme invalide → 404 (ne rien révéler).
        if (!int.TryParse(esnIdRaw, out var esnId) || !TryNormalizeEnv(envCodeRaw, out var envCode))
        {
            return await NotFoundAsync(context, esnIdRaw, envCodeRaw);
        }

        var schema = await esns.FindSchemaByEsnShortIdAndEnvCodeAsync(esnId, envCode, ct);
        if (schema is null)
        {
            return await NotFoundAsync(context, esnIdRaw, envCodeRaw);
        }

        // Autorisation par RATTACHEMENT identité → env (défaut ADR-015) : l'oid du consultant OU
        // l'appId du connecteur doit être rattaché à cet env.
        // « Le chemin selectionne, le rattachement autorise » (ADR-015). Depuis #80, une identite
        // peut servir plusieurs clients : la question n'est donc plus « quel est SON tenant » mais
        // « a-t-elle droit a CELUI-CI ».
        var entitled = await identityMap.IsAttachedAsync(caller.UserId, schema, context.RequestAborted)
            || await identityMap.IsAttachedAsync(caller.AppId, schema, context.RequestAborted);

        // Voie fédérée optionnelle : le tid de l'appelant désigne l'ESN propriétaire de l'env.
        if (!entitled && configuration.GetValue("D365ConsultantAgent:Federated:Enabled", false))
        {
            var callerEsn = await esns.FindByEntraTenantAsync(caller.EntraTenantId, ct);
            var envEsn = await esns.FindEsnIdForTenantAsync(schema, ct);
            entitled = callerEsn is not null && envEsn is not null && callerEsn.Id == envEsn;
        }

        if (!entitled)
        {
            // Appelant ANONYME (aucune identité) : renvoyer le DÉFI 401 (WWW-Authenticate +
            // resource_metadata) plutôt qu'un 403 cul-de-sac — c'est ce qui permet à un client MCP
            // (Claude…) de découvrir où s'authentifier depuis une URL de connecteur. Un appelant
            // AUTHENTIFIÉ mais non rattaché reste un 403 franc.
            if (context.User?.Identity?.IsAuthenticated != true
                && (context.RequestServices?.GetService(typeof(McpAuthOptions)) as McpAuthOptions)?.Mode == McpAuthMode.Entra)
            {
                await context.ChallengeAsync();
                return false;
            }

            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { error = "forbidden", message = "Caller is not entitled to this environment." });
            return false;
        }

        tenantContext.TenantSchema = schema;
        // L'habilitation est établie : elle tient lieu d'autorisation pour l'endpoint MCP (F-1008).
        context.Items[McpAuthOptions.EntitledItemKey] = true;
        return true;
    }

    private static bool TryNormalizeEnv(string raw, out string normalized)
    {
        try
        {
            normalized = EnvCode.Normalize(raw);
            return true;
        }
        catch (ArgumentException)
        {
            normalized = string.Empty;
            return false;
        }
    }

    private static async Task<bool> NotFoundAsync(HttpContext context, string esnId, string envCode)
    {
        // 404 uniforme (ESN inconnue, env inconnu, ou hors de l'ESN) : on ne révèle aucune existence.
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        await context.Response.WriteAsJsonAsync(new { error = "not_found", message = $"No environment '{envCode}' under ESN '{esnId}'." });
        return false;
    }

    private static bool Validate(HttpContext context, string tenant, out string? error)
    {
        try
        {
            TenantSchemaName.Validate(tenant);
            error = null;
            return true;
        }
        catch (ArgumentException ex)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            error = ex.Message;
            return false;
        }
    }
}
