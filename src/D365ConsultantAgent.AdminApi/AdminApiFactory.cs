using System.Security.Claims;
using System.Text.Json;
using System.Text.RegularExpressions;
using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.ControlPlane.Repositories;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;
using Microsoft.AspNetCore.Http.Json;

namespace D365ConsultantAgent.AdminApi;

/// <summary>
/// Admin console API (F-401, cadrage §10.1): tenant directory and onboarding, client
/// profiles (conventions, publisher whitelist, write scope), suspension, connection tests
/// and secret-POINTER rotation. Secret values never transit nor persist here (I9) — the API
/// stores Key Vault / user-secrets references only. Auth: DevAuth in dev; Entra ID arrives
/// with the console front (F-402, proposition #4).
/// </summary>
public static class AdminApiFactory
{
    private static readonly Regex SecretValuePattern = new(
        @"""(password|clientSecret|pat|secret)""\s*:", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    public static WebApplication BuildApp(
        string[] args,
        IDictionary<string, string?>? configurationOverrides = null,
        Action<IServiceCollection>? configureServices = null)
    {
        // Le web root par défaut est <répertoire courant>/wwwroot. Sous
        // WEBSITE_RUN_FROM_PACKAGE le répertoire courant du processus n'est pas celui de
        // l'application, et la console n'était alors pas servie (404, constaté sur Azure le
        // 19/07/2026). On l'ancre à côté de l'assembly, là où `dotnet publish` la dépose.
        var webRoot = Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            WebRootPath = Directory.Exists(webRoot) ? webRoot : null,
        });
        if (configurationOverrides is not null)
        {
            builder.Configuration.AddInMemoryCollection(configurationOverrides);
        }

        builder.Services.Configure<JsonOptions>(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);

        var connectionString = builder.Configuration.GetConnectionString("ControlPlane")
            ?? throw new InvalidOperationException("ConnectionStrings:ControlPlane is required (user-secrets in dev).");
        builder.Services.AddSingleton(new TenantSchemaManager(connectionString));
        builder.Services.AddSingleton(new TenantRegistry(connectionString));
        builder.Services.AddSingleton(new EsnRegistry(connectionString));
        builder.Services.AddSingleton(new IdentityTenantMap(connectionString));
        builder.Services.AddSingleton(new AccessDenialLog(connectionString));
        // F-1006 : invitation d'admin d'ESN. Graph si l'exploitant l'a activé + accordé User.Invite.All,
        // sinon mode manuel (aucun privilège requis).
        builder.Services.AddSingleton<IEsnAdminInviter>(
            builder.Configuration.GetValue("D365ConsultantAgent:Graph:Enabled", false)
                ? new GraphEsnAdminInviter(
                    builder.Configuration["D365ConsultantAgent:Console:Url"] ?? "https://localhost",
                    builder.Configuration["D365ConsultantAgent:Graph:ConsoleSpObjectId"],
                    builder.Configuration["D365ConsultantAgent:Graph:EsnAdminRoleId"])
                : new ManualEsnAdminInviter());
        builder.Services.AddSingleton(builder.Configuration.GetSection(EsnProfileOptions.SectionName).Get<EsnProfileOptions>()
            ?? new EsnProfileOptions());
        builder.Services.AddSingleton(builder.Configuration.GetSection(DataverseConnectionOptions.SectionName).Get<DataverseConnectionOptions>()
            ?? new DataverseConnectionOptions());

        // Console front (Vite dev server / Static Web Apps) — API is DevAuth for now, the
        // CORS policy tightens with Entra at deployment time.
        builder.Services.AddCors();
        configureServices?.Invoke(builder.Services);

        var app = builder.Build();
        app.UseCors(policy => policy.AllowAnyOrigin().AllowAnyMethod().AllowAnyHeader());
        var config = app.Configuration;
        var esnRegistry = app.Services.GetRequiredService<EsnRegistry>();

        ControlPlaneDbContext Db(string schema)
        {
            TenantSchemaName.Validate(schema);
            return new ControlPlaneDbContext(ControlPlaneDbContextOptionsFactory.Create(connectionString, schema));
        }

        // ---- Migrations des clients EXISTANTS, au demarrage --------------------------------
        //
        // Le defaut, constate le 16/08/2026 en jouant le premier test reel des applications :
        // `EnsureTenantAsync` — qui applique les migrations — n'etait appele qu'a la CREATION d'un
        // client. Un schema deja provisionne ne recevait donc jamais les migrations suivantes. La
        // migration 0007 (archivage) a ainsi ete deployee sans etre appliquee, et **tout tool lisant
        // le profil client est tombe** sur « column f.ArchivedAtUtc does not exist ».
        //
        // Ce n'etait pas un defaut de la migration : c'est qu'il n'existait aucun moment ou les
        // migrations rencontrent les schemas existants. Ajouter une colonne cassait donc la
        // production en silence, et la seule chose qui l'avait cache jusqu'ici est qu'aucune
        // migration n'etait sortie depuis que des clients vivent longtemps.
        //
        // Le passage est ici, au demarrage de l'API qui provisionne — pas dans le serveur MCP, qui
        // sert des requetes et n'a pas a modifier un schema sous lui.
        //
        // Synchrone a dessein : l'API ne doit pas servir une seule requete avant que les schemas
        // soient a jour. Servir sur un schema incomplet est exactement ce qu'on repare ici.
        var schemasAMigrer = app.Services.GetRequiredService<TenantRegistry>();
        var journalDemarrage = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("Migrations");
        try
        {
            var tenants = schemasAMigrer.ListAsync().GetAwaiter().GetResult();
            var manager = new TenantSchemaManager(connectionString);
            foreach (var tenant in tenants)
            {
                try
                {
                    manager.EnsureTenantAsync(tenant.Schema).GetAwaiter().GetResult();
                }
                catch (Exception ex)
                {
                    // Un client qu'on ne sait pas migrer ne doit pas empecher les autres de
                    // fonctionner : on le nomme et on continue.
                    journalDemarrage.LogError(ex, "Migrations non appliquees sur le client {Schema}", tenant.Schema);
                }
            }

            journalDemarrage.LogInformation("Migrations verifiees sur {Count} client(s).", tenants.Count);
        }
        catch (Exception ex)
        {
            // Base injoignable au demarrage : l'API demarre quand meme et le dira a chaque appel,
            // plutot que de refuser de demarrer et de laisser un service muet.
            journalDemarrage.LogError(ex, "Impossible de verifier les migrations des clients au demarrage.");
        }

        // The admin console (console/dist) is served by this host when its files are published
        // under wwwroot. Écart assumé vs cadrage §10 (Static Web App) : la console est une
        // application d'administration pour quelques utilisateurs — la distribution CDN
        // n'apporte rien, tandis que servir depuis l'API donne UNE seule frontière
        // d'authentification (Easy Auth Entra protège déjà tout), la même origine (aucun CORS)
        // et une ressource de moins à déployer.
        app.UseDefaultFiles();
        app.UseStaticFiles();

        // Sonde de disponibilité, volontairement anonyme (exclue d'Easy Auth) : elle ne révèle
        // rien d'exploitable. `console` dit si le front est bien embarqué dans le déploiement —
        // c'est ce champ qui aurait immédiatement révélé le zip aplati du 19/07/2026.
        //
        // Elle interroge le **plan de contrôle**, et pas seulement le processus. Découvert le
        // 29/07 en répétant une restauration : avec une base injoignable, la sonde répondait « ok »
        // alors qu'aucun endpoint ne pouvait servir. Or c'est cette URL qu'Azure App Service
        // interroge (`healthCheckPath`) — l'application était donc déclarée saine, le trafic
        // maintenu, et rien n'alertait. Le seul signal auquel on se fie pendant un incident était
        // précisément celui qui mentait.
        //
        // Le délai est court et borné : une sonde qui attend est une sonde qui ment aussi, plus
        // lentement.
        app.MapGet("/healthz", async (CancellationToken ct) =>
        {
            var console = File.Exists(Path.Combine(webRoot, "index.html")) ? "served" : "absent";
            string? failure = null;

            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(3));

                await using var connection = new Npgsql.NpgsqlConnection(connectionString);
                await connection.OpenAsync(timeout.Token);
                await using var command = new Npgsql.NpgsqlCommand("SELECT 1", connection);
                await command.ExecuteScalarAsync(timeout.Token);
            }
            catch (Exception ex)
            {
                failure = ex.GetType().Name;
            }

            // 503 plutôt que 200 : c'est ce code qui fait sortir l'instance de la rotation et
            // remonter dans les alertes. Le motif reste un nom de type — jamais la chaîne de
            // connexion ni le détail interne, la sonde étant anonyme.
            return failure is null
                ? Results.Ok(new { status = "ok", service = "D365ConsultantAgent.AdminApi", console, database = "ok" })
                : Results.Json(
                    new { status = "degraded", service = "D365ConsultantAgent.AdminApi", console, database = "unreachable", reason = failure },
                    statusCode: StatusCodes.Status503ServiceUnavailable);
        });

        // --- ESN (read-only host configuration, #12) -------------------------------------
        // --- Autorisation (ADR-006, F-603) -----------------------------------------------
        // Règle **globale** plutôt qu'un attribut par endpoint : un endpoint ajouté demain est
        // protégé d'office, alors qu'un attribut s'oublie. La frontière suit la méthode HTTP —
        // lire est ouvert à tout rôle connu, **changer l'état** est réservé aux administrateurs :
        // un consultant ne doit pas pouvoir suspendre le tenant d'un client en production.
        // Défaut par environnement : DevAuth en Development (aucun Easy Auth devant sur le poste
        // du développeur — sans ça la console locale se prend 401 sur tout), EasyAuth partout
        // ailleurs. Azure tourne en Production : le défaut y est donc le mode protégé.
        var consoleAuth = config["D365ConsultantAgent:Console:AuthMode"]
            ?? (app.Environment.IsDevelopment() ? "DevAuth" : "EasyAuth");
        var devAuth = string.Equals(consoleAuth, "DevAuth", StringComparison.OrdinalIgnoreCase);
        if (devAuth)
        {
            app.Logger.LogWarning(
                "D365ConsultantAgent:Console:AuthMode=DevAuth — the admin API is NOT authorising anyone. "
                + "Development only: never run this mode behind a public endpoint.");
        }

        app.Use(async (context, next) =>
        {
            if (devAuth || !context.Request.Path.StartsWithSegments("/api"))
            {
                await next();
                return;
            }

            var principal = EasyAuthPrincipal.FromHeader(context.Request.Headers[EasyAuthPrincipal.HeaderName]);
            if (principal is null)
            {
                // Easy Auth renvoie déjà 401 en amont ; si on arrive ici sans principal, c'est que
                // la protection de plateforme manque — on refuse plutôt que de servir en clair.
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                await context.Response.WriteAsJsonAsync(new { error = "unauthenticated" });
                return;
            }

            context.User = principal;
            var allowed = HttpMethods.IsGet(context.Request.Method)
                ? ConsoleRoles.All
                : new[] { ConsoleRoles.D365ConsultantAgentAdmin, ConsoleRoles.EsnAdmin };

            if (!allowed.Any(principal.IsInRole))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                await context.Response.WriteAsJsonAsync(new
                {
                    error = "forbidden",
                    message = $"This operation requires one of: {string.Join(", ", allowed)}.",
                });
                return;
            }

            await next();
        });

        // F-604 — garde d'accès par-tenant (codée globalement, jamais endpoint par endpoint) : un
        // `Esn.Admin`/`Esn.Consultant` n'atteint les sous-ressources d'un client
        // (`/api/tenants/{schema}/*`) que si ce client appartient à SON ESN. L'éditeur (et DevAuth,
        // non authentifié) traversent. **404** plutôt que 403 : ne pas révéler l'existence d'un client
        // d'une autre ESN.
        app.Use(async (context, next) =>
        {
            if (context.Request.Path.StartsWithSegments("/api/tenants", out var rest) && rest.HasValue)
            {
                var segments = rest.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries) ?? [];
                if (segments.Length >= 2) // {schema}/{sous-ressource}
                {
                    var esns = context.RequestServices.GetRequiredService<EsnRegistry>();
                    var (isEditor, esnId) = await ResolveCallerEsnAsync(context, esns, context.RequestAborted);
                    if (!isEditor)
                    {
                        var tenantEsn = await esns.FindEsnIdForTenantAsync(segments[0], context.RequestAborted);
                        if (esnId is null || tenantEsn != esnId)
                        {
                            context.Response.StatusCode = StatusCodes.Status404NotFound;
                            await context.Response.WriteAsJsonAsync(new { error = "not_found" });
                            return;
                        }
                    }
                }
            }

            await next();
        });

        // L'ESN vient désormais de l'annuaire (ADR-006 étape 2). La configuration `Esn:*` reste
        // la graine d'amorçage d'une instance neuve : elle crée l'ESN si l'annuaire est vide,
        // puis c'est la donnée qui fait foi.
        app.MapGet("/api/esn", async (EsnRegistry registry, EsnProfileOptions seed, CancellationToken ct) =>
        {
            var known = await registry.ListAsync(ct);
            if (known.Count == 0 && !string.IsNullOrWhiteSpace(seed.Name))
            {
                var seeded = await registry.UpsertAsync(seed.Name, namingConventionsJson: seed.NamingConventionsJson, cancellationToken: ct);
                return Results.Ok(new { seeded.Name, NamingConventionsJson = seeded.NamingConventionsJson, seeded.Id });
            }

            return Results.Ok(known.Select(e => new { e.Name, e.NamingConventionsJson, e.Id }));
        });

        // Rattachement d'un client à une ESN, et correspondance annuaire Entra → ESN. Réservé à
        // l'éditeur : une ESN ne se rattache pas elle-même à un autre annuaire.
        app.MapPost("/api/esn", async (
            UpsertEsnRequest request, EsnRegistry registry, HttpContext http, CancellationToken ct) =>
        {
            // Onboarder/rattacher une ESN est une action d'éditeur. DevAuth (poste de dev, aucun
            // principal) traverse comme partout ailleurs — sinon l'assistant d'ESN serait injouable en local.
            if (!devAuth && !http.User.IsInRole(ConsoleRoles.D365ConsultantAgentAdmin))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return Results.BadRequest(new { error = "name is required." });
            }

            var esn = await registry.UpsertAsync(request.Name, request.EntraTenantId, request.NamingConventionsJson, ct,
                request.KeyVaultUri, request.BlobContainer, request.DatabaseName);
            return Results.Ok(new { esn.Id, esn.ShortId, esn.Name, esn.EntraTenantId, esn.KeyVaultUri, esn.BlobContainer, esn.DatabaseName });
        });

        // --- Rattachement identité → ESN (F-1005) : qui administre / consulte quelle ESN ----------
        // En annuaire unique, c'est ce rattachement (pas le tid) qui cadre la console. L'éditeur en
        // est maître ; un Esn.Admin peut lister les siens.
        app.MapGet("/api/esn/{id:guid}/identities", async (Guid id, EsnRegistry esns, HttpContext http, CancellationToken ct) =>
        {
            var (isEditor, esnId) = await ResolveCallerEsnAsync(http, esns, ct);
            if (!isEditor && esnId != id)
            {
                return Results.NotFound(new { error = "not_found" });
            }

            var identities = await esns.ListEsnIdentitiesAsync(id, ct);
            return Results.Ok(identities.Select(i => new { i.IdentityId, i.DisplayName, i.CreatedAtUtc }));
        });

        app.MapPost("/api/esn/{id:guid}/identities", async (
            Guid id, MapEsnIdentityRequest request, EsnRegistry esns, HttpContext http, CancellationToken ct) =>
        {
            // Décider qui administre une ESN est une action d'éditeur (DevAuth traverse).
            if (!devAuth && !http.User.IsInRole(ConsoleRoles.D365ConsultantAgentAdmin))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (string.IsNullOrWhiteSpace(request.IdentityId))
            {
                return Results.BadRequest(new { error = "identityId is required (the oid / email of the ESN admin)." });
            }

            await esns.MapIdentityToEsnAsync(request.IdentityId, id, request.DisplayName, ct);
            return Results.Ok(new { request.IdentityId, esnId = id, request.DisplayName });
        });

        app.MapDelete("/api/esn/{id:guid}/identities/{identityId}", async (
            Guid id, string identityId, EsnRegistry esns, HttpContext http, CancellationToken ct) =>
        {
            if (!devAuth && !http.User.IsInRole(ConsoleRoles.D365ConsultantAgentAdmin))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            await esns.UnmapIdentityFromEsnAsync(identityId, ct);
            return Results.Ok(new { identityId, unmapped = true });
        });

        // F-1006 (option A) : à l'onboarding, créer l'accès console de l'admin d'ESN. La console
        // l'invite (Graph, si activé), puis le rattache aussitôt à l'ESN. En mode manuel, elle rend
        // la marche à suivre. Éditeur uniquement.
        app.MapPost("/api/esn/{id:guid}/invite", async (
            Guid id, InviteEsnAdminRequest request, EsnRegistry esns, IEsnAdminInviter inviter, HttpContext http, CancellationToken ct) =>
        {
            if (!devAuth && !http.User.IsInRole(ConsoleRoles.D365ConsultantAgentAdmin))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (string.IsNullOrWhiteSpace(request.Email))
            {
                return Results.BadRequest(new { error = "email is required." });
            }

            var invite = await inviter.InviteAsync(request.Email, ct);
            if (!string.IsNullOrWhiteSpace(invite.Oid))
            {
                // Rattachement immédiat identité → ESN (F-1005) : l'admin est cadré dès sa 1re connexion.
                await esns.MapIdentityToEsnAsync(invite.Oid, id, request.Email, ct);
            }

            return Results.Ok(new { esnId = id, invite.Automated, invite.RoleAssigned, invite.Oid, invite.RedeemUrl, invite.Note });
        });

        // --- Qui suis-je (F-802) ---------------------------------------------------------
        // La visibilité de la console **dérive du rôle** : l'éditeur voit tout, un Esn.Admin gère
        // ses clients, un Esn.Consultant est en lecture seule. Le cadrage des *données* est déjà
        // imposé côté serveur (F-603 par méthode HTTP, F-604 par ESN) — cet endpoint ne fait
        // qu'informer le front pour qu'il **n'affiche pas** des commandes que l'appelant ne peut
        // pas utiliser (confort, pas frontière : la frontière reste le serveur).
        // URL publique du serveur MCP : la console la sert telle quelle dans les URLs de connecteur.
        // Configurée explicitement (`D365ConsultantAgent:Mcp:PublicUrl`) plutôt que devinée depuis l'origine de
        // la console — deux hôtes distincts, et une déduction par substitution de chaîne casserait
        // au premier renommage.
        var mcpBaseUrl = (config["D365ConsultantAgent:Mcp:PublicUrl"] ?? string.Empty).TrimEnd('/');

        app.MapGet("/api/me", async (HttpContext http, EsnRegistry esns, CancellationToken ct) =>
        {
            if (devAuth)
            {
                return Results.Ok(new
                {
                    authMode = "DevAuth",
                    role = (string?)ConsoleRoles.D365ConsultantAgentAdmin,
                    isEditor = true,
                    canWrite = true,
                    esnId = (Guid?)null,
                    esnName = (string?)null,
                    // Aucune identité en DevAuth : l'API n'authentifie personne. On renvoie donc
                    // `null` plutôt qu'un utilisateur de façade — la console affiche le mode, et
                    // inventer un nom mentirait précisément là où la confusion est dangereuse.
                    userName = (string?)null,
                    userEmail = (string?)null,
                    mcpBaseUrl,
                });
            }

            var (isEditor, esnId) = await ResolveCallerEsnAsync(http, esns, ct);
            var canWrite = http.User.IsInRole(ConsoleRoles.D365ConsultantAgentAdmin) || http.User.IsInRole(ConsoleRoles.EsnAdmin);
            var role = ConsoleRoles.All.FirstOrDefault(http.User.IsInRole);
            string? esnName = esnId is null ? null : (await esns.ListAsync(ct)).FirstOrDefault(e => e.Id == esnId)?.Name;
            var (userName, userEmail) = DescribeCaller(http.User);

            return Results.Ok(new { authMode = "EasyAuth", role, isEditor, canWrite, esnId, esnName, userName, userEmail, mcpBaseUrl });
        });

        // --- Console Éditeur : annuaire des ESN (F-803) ----------------------------------
        // L'éditeur voit toutes les ESN ; un Esn.Admin ne voit que la sienne (même cadrage que
        // /api/tenants). DevAuth = éditeur. `status` est dérivé de la donnée (une ESN sans annuaire
        // Entra ne peut encore authentifier personne) — pas un état de cycle de vie à faire respecter.
        app.MapGet("/api/esns", async (EsnRegistry esns, HttpContext http, CancellationToken ct) =>
        {
            var (isEditor, esnId) = await ResolveCallerEsnAsync(http, esns, ct);
            var visible = (await esns.ListAsync(ct)).Where(e => isEditor || e.Id == esnId);

            var result = new List<object>();
            foreach (var e in visible)
            {
                var clients = await esns.ListTenantSchemasAsync(e.Id, ct);
                result.Add(new
                {
                    e.Id, e.ShortId, e.Name, e.EntraTenantId, e.NamingConventionsJson, e.CreatedAtUtc,
                    e.KeyVaultUri, e.BlobContainer, e.DatabaseName, e.IsSuspended,
                    clientCount = clients.Count,
                    // Une ESN est « isolée » dès qu'elle a son coffre ET son conteneur dédiés (offre premium) ;
                    // sinon elle partage les ressources mutualisées, ce qui est le cas nominal.
                    isolation = !string.IsNullOrWhiteSpace(e.KeyVaultUri) && !string.IsNullOrWhiteSpace(e.BlobContainer)
                        ? "isolated"
                        : "shared",
                });
            }

            return Results.Ok(result);
        });

        // Corriger la fiche d'une ESN. Sans cela, une faute de frappe au moment de l'onboarding
        // restait gravée : la console savait créer une ESN mais pas la relire ni la reprendre.
        // Éditeur uniquement — une ESN ne se renomme pas elle-même, et l'annuaire Entra qu'elle
        // déclare décide de qui s'authentifie.
        app.MapPut("/api/esns/{id:guid}", async (
            Guid id, UpsertEsnRequest request, EsnRegistry esns, HttpContext http, CancellationToken ct) =>
        {
            if (!devAuth && !http.User.IsInRole(ConsoleRoles.D365ConsultantAgentAdmin))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            if (string.IsNullOrWhiteSpace(request.Name))
            {
                return Results.BadRequest(new { error = "name is required." });
            }

            var updated = await esns.UpdateAsync(
                id, request.Name.Trim(), Blank(request.EntraTenantId), Blank(request.NamingConventionsJson), ct);

            return updated is null
                ? Results.NotFound(new { error = "not_found" })
                : Results.Ok(new { updated.Id, updated.ShortId, updated.Name, updated.EntraTenantId, updated.NamingConventionsJson });

            // Un champ vidé dans le formulaire veut dire « efface-le », pas « chaîne vide ».
            static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        });

        // Proposition #29 : suspendre une organisation coupe **tous** ses environnements d'un geste.
        // Réservé à l'éditeur — une organisation ne se suspend pas elle-même, et un de ses admins ne
        // doit pas pouvoir lever une suspension décidée par l'éditeur (impayé, incident).
        app.MapPost("/api/esns/{id:guid}/{action:regex(^(suspend|resume)$)}", async (
            Guid id, string action, EsnRegistry esns, HttpContext http, CancellationToken ct) =>
        {
            if (!devAuth && !http.User.IsInRole(ConsoleRoles.D365ConsultantAgentAdmin))
            {
                return Results.StatusCode(StatusCodes.Status403Forbidden);
            }

            var suspended = action == "suspend";
            return await esns.SetSuspendedAsync(id, suspended, ct)
                ? Results.Ok(new { id, suspended })
                : Results.NotFound(new { error = "not_found" });
        });

        // Usage agrégé d'une ESN = somme sur SES clients (facturation par ESN, U7). L'éditeur voit
        // n'importe quelle ESN ; un Esn.Admin uniquement la sienne (sinon 404, on ne la révèle pas).
        app.MapGet("/api/esns/{id:guid}/usage", async (
            Guid id, string? month, EsnRegistry esns, TenantRegistry tenants, HttpContext http, CancellationToken ct) =>
        {
            var (isEditor, esnId) = await ResolveCallerEsnAsync(http, esns, ct);
            if (!isEditor && esnId != id)
            {
                return Results.NotFound(new { error = "not_found" });
            }

            var esn = (await esns.ListAsync(ct)).FirstOrDefault(e => e.Id == id);
            if (esn is null)
            {
                return Results.NotFound(new { error = $"No ESN '{id}'." });
            }

            var schemas = await esns.ListTenantSchemasAsync(id, ct);
            var names = (await tenants.ListAsync(ct)).ToDictionary(t => t.Schema, t => t.DisplayName, StringComparer.Ordinal);

            var perClient = new List<object>();
            var totals = new Dictionary<(string Kind, string Unit), (int Calls, decimal Quantity)>();
            string? resolvedMonth = null;
            foreach (var schema in schemas)
            {
                var records = await UsageRecordsAsync(schema, month, ct);
                if (records is null)
                {
                    return Results.BadRequest(new { error = "month must be yyyy-MM." });
                }

                perClient.Add(new
                {
                    schema,
                    displayName = names.GetValueOrDefault(schema, schema),
                    calls = records.Count,
                    quantity = records.Sum(r => r.Quantity),
                });

                foreach (var r in records)
                {
                    var key = (r.Kind.ToString(), r.Unit);
                    var current = totals.GetValueOrDefault(key);
                    totals[key] = (current.Calls + 1, current.Quantity + r.Quantity);
                    resolvedMonth ??= r.OccurredAtUtc.ToString("yyyy-MM");
                }
            }

            return Results.Ok(new
            {
                esnId = id,
                esnName = esn.Name,
                month = month ?? resolvedMonth,
                perClient,
                totals = totals
                    .OrderBy(t => t.Key.Kind).ThenBy(t => t.Key.Unit)
                    .Select(t => new { kind = t.Key.Kind, unit = t.Key.Unit, calls = t.Value.Calls, quantity = t.Value.Quantity }),
            });
        });

        // --- Signaux de sécurité (F-902) : refus visibles + corrélés, anomalie sur répétition ----
        // Deux sources, une même lecture : les refus de la **gate** d'écriture (I2, suspension) sont
        // dans `ff_actionlog` (par tenant, avec run/ticket) ; les refus d'**auth** (401/403) sont dans
        // `public.ff_access_denied` (sans tenant). Un « pic » = au moins `RefusalSpikeThreshold` refus
        // sur la fenêtre — le signal d'anomalie sur répétition.
        var refusalSpikeThreshold = config.GetValue("D365ConsultantAgent:Security:RefusalSpikeThreshold", 5);

        app.MapGet("/api/tenants/{schema}/security", async (string schema, int? windowMinutes, CancellationToken ct) =>
        {
            var window = windowMinutes ?? 60;
            var since = DateTime.UtcNow.AddMinutes(-window);
            await using var db = Db(schema);
            List<ActionLogEntry> refusals = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
                db.ActionLog.Where(e => e.Outcome == ActionOutcome.Refused && e.OccurredAtUtc >= since), ct);

            return Results.Ok(new
            {
                schema,
                windowMinutes = window,
                refusalCount = refusals.Count,
                spike = refusals.Count >= refusalSpikeThreshold,
                refusals = refusals
                    .OrderByDescending(e => e.OccurredAtUtc)
                    .Select(e => new { e.OccurredAtUtc, tool = e.ToolName, actor = e.Actor, e.WorkItemId, e.RunId }),
            });
        });

        app.MapGet("/api/security/auth-denials", async (
            int? windowMinutes, AccessDenialLog denials, EsnRegistry esns, HttpContext http, CancellationToken ct) =>
        {
            var window = windowMinutes ?? 60;
            var (isEditor, esnId) = await ResolveCallerEsnAsync(http, esns, ct);

            // Un non-éditeur ne voit que les refus rattachés à SON annuaire Entra (tid). Un refus
            // anonyme (401 sans jeton) n'a pas d'annuaire : seul l'éditeur le voit.
            string? esnTid = null;
            if (!isEditor)
            {
                esnTid = esnId is null ? null : (await esns.ListAsync(ct)).FirstOrDefault(e => e.Id == esnId)?.EntraTenantId;
                if (esnTid is null)
                {
                    return Results.Ok(new { windowMinutes = window, count = 0, spike = false, denials = Array.Empty<object>() });
                }
            }

            var rows = await denials.ListAsync(DateTime.UtcNow.AddMinutes(-window), esnTid, ct);
            return Results.Ok(new
            {
                windowMinutes = window,
                count = rows.Count,
                spike = rows.Count >= refusalSpikeThreshold,
                denials = rows.Select(d => new { d.OccurredAtUtc, d.Status, d.Reason, d.Identity, d.AppId, d.EsnTenantId, d.Path }),
            });
        });

        // --- Tenants ---------------------------------------------------------------------
        app.MapGet("/api/tenants", async (TenantRegistry registry, EsnRegistry esns, HttpContext http, CancellationToken ct) =>
        {
            // ?includeArchived=true pour revoir les clients archives : rien n'est detruit, seulement
            // range (#82).
            var includeArchived = string.Equals(
                http.Request.Query["includeArchived"], "true", StringComparison.OrdinalIgnoreCase);

            var (isEditor, esnId) = await ResolveCallerEsnAsync(http, esns, ct);
            // Non-éditeur : ne voit QUE les clients de son ESN (jamais une autre). Pas d'ESN → rien.
            HashSet<string>? allowed = isEditor
                ? null
                : new HashSet<string>(
                    esnId is null ? [] : await esns.ListTenantSchemasAsync(esnId.Value, ct),
                    StringComparer.Ordinal);

            // Une seule requête pour tous les connecteurs, au lieu d'une par client.
            var routings = await esns.ListConnectorRoutingsAsync(ct);

            var visible = (await registry.ListAsync(ct))
                .Where(t => allowed is null || allowed.Contains(t.Schema))
                .ToList();

            // …et une seule pour tous les états de suspension. Ouvrir un DbContext par client pour
            // lire un booléen coûtait un aller-retour réseau par ligne affichée.
            var suspended = await registry.GetSuspensionFlagsAsync(visible.Select(t => t.Schema), ct);

            // #82 : les clients ARCHIVES sortent de la liste par defaut. Apres cinq environnements
            // jetables, la console en montrait cinq dont un seul vivait, sans qu'aucun signe ne les
            // distingue — un suspendu ressemble a un actif tant qu'on n'ouvre pas sa fiche.
            var archives = await registry.GetArchiveDatesAsync(visible.Select(t => t.Schema), ct);

            var tenants = new List<object>();
            foreach (var tenant in visible)
            {
                var archiveLe = archives.GetValueOrDefault(tenant.Schema);
                if (archiveLe is not null && !includeArchived)
                {
                    continue;
                }

                var routing = routings.GetValueOrDefault(tenant.Schema);
                tenants.Add(new
                {
                    tenant.Schema,
                    tenant.DisplayName,
                    tenant.CreatedAtUtc,
                    IsSuspended = suspended.GetValueOrDefault(tenant.Schema),
                    // Une DATE, pas un booleen : devant une liste d'archives, la seule question
                    // qu'on se pose est « depuis quand ? ».
                    ArchivedAtUtc = archiveLe,
                    // F-1004 : URL de connecteur prête à copier (null si l'env n'est pas encore rattaché à une ESN).
                    ConnectorPath = routing is null ? null : $"/mcp/{routing.EsnShortId}/{routing.EnvCode}",
                    // Le numéro de l'ESN propriétaire : la fiche d'une ESN liste SES clients sans
                    // avoir à découper son chemin de connecteur.
                    EsnShortId = routing?.EsnShortId,
                });
            }

            return Results.Ok(tenants);
        });

        app.MapPost("/api/tenants", async (
            CreateTenantRequest request, TenantSchemaManager schemas, TenantRegistry registry,
            EsnRegistry esns, HttpContext http, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Schema) || string.IsNullOrWhiteSpace(request.DisplayName))
            {
                return Results.BadRequest(new { error = "schema and displayName are required." });
            }

            try
            {
                TenantSchemaName.Validate(request.Schema);
            }
            catch (ArgumentException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }

            var registered = await registry.RegisterAsync(request.Schema, request.DisplayName, ct);
            if (!registered)
            {
                return Results.Conflict(new { error = $"Tenant '{request.Schema}' already exists." });
            }

            await schemas.EnsureTenantAsync(request.Schema, ct);
            await using (var db = Db(request.Schema))
            {
                await new ClientProfileRepository(db).UpsertAsync(new ClientProfile
                {
                    Name = request.DisplayName,
                    DefaultPublisher = request.DefaultPublisher,
                    AllowedPublishersJson = request.AllowedPublishers is { Length: > 0 }
                        ? JsonSerializer.Serialize(request.AllowedPublishers)
                        : null,
                }, ct);
            }

            // F-604 : le nouveau client rejoint l'ESN de l'appelant (ou celle indiquée par l'éditeur).
            var (isEditor, esnId) = await ResolveCallerEsnAsync(http, esns, ct);
            var attachTo = isEditor ? request.EsnId : esnId;
            if (attachTo is not null)
            {
                await esns.AttachTenantAsync(request.Schema, attachTo.Value, ct);

                // F-1004 : code d'env (normalisé, unique PAR ESN) + Org Id Dataverse. Fournis à
                // l'onboarding ; à défaut le code = schéma (déjà unique). Doublon dans l'ESN → 409.
                try
                {
                    await esns.SetEnvMetadataAsync(request.Schema, request.EnvCode ?? request.Schema, request.DataverseOrgId, ct);
                }
                catch (Npgsql.PostgresException ex) when (ex.SqlState == "23505")
                {
                    return Results.Conflict(new { error = $"Le code d'env « {request.EnvCode} » existe déjà dans cette ESN." });
                }
            }

            return Results.Created($"/api/tenants/{request.Schema}", new { request.Schema, request.DisplayName, esnId = attachTo });
        });

        // Rattacher un client existant à une ESN (ou l'y déplacer) + fixer son code d'environnement.
        // Indispensable pour réparer un client créé sans ESN — cas rencontré en réel le 22/07 : un
        // éditeur onboardait un client sans préciser l'ESN, et obtenait un client **orphelin**, donc
        // sans connecteur, sans aucun moyen de le rattacher après coup.
        app.MapPut("/api/tenants/{schema}/esn", async (
            string schema, AttachTenantRequest request, EsnRegistry esns, TenantRegistry tenants, HttpContext http, CancellationToken ct) =>
        {
            var (isEditor, callerEsnId) = await ResolveCallerEsnAsync(http, esns, ct);
            var target = isEditor ? request.EsnId : callerEsnId;
            if (target is null)
            {
                return Results.BadRequest(new { error = "esnId is required." });
            }

            if (!await tenants.ExistsAsync(schema, ct))
            {
                return Results.NotFound(new { error = $"Client '{schema}' does not exist." });
            }

            await esns.AttachTenantAsync(schema, target.Value, ct);
            try
            {
                await esns.SetEnvMetadataAsync(schema, request.EnvCode ?? schema, request.DataverseOrgId, ct);
            }
            catch (Npgsql.PostgresException ex) when (ex.SqlState == "23505")
            {
                return Results.Conflict(new { error = $"Le code d'env « {request.EnvCode} » existe déjà dans cette ESN." });
            }

            var routing = await esns.FindConnectorRoutingAsync(schema, ct);
            return Results.Ok(new
            {
                schema,
                esnId = target,
                connectorPath = routing is null ? null : $"/mcp/{routing.EsnShortId}/{routing.EnvCode}",
            });
        });

        // --- Profile ---------------------------------------------------------------------
        app.MapGet("/api/tenants/{schema}/profile", async (string schema, CancellationToken ct) =>
        {
            await using var db = Db(schema);
            var profile = await new ClientProfileRepository(db).GetAsync(ct);
            return profile is null
                ? Results.NotFound(new { error = $"No profile for tenant '{schema}'." })
                : Results.Ok(ProfileResponse.From(profile));
        });

        app.MapPut("/api/tenants/{schema}/profile", async (
            string schema, UpdateProfileRequest request, CancellationToken ct) =>
        {
            await using var db = Db(schema);
            var repository = new ClientProfileRepository(db);
            var profile = await repository.GetAsync(ct);
            if (profile is null)
            {
                return Results.NotFound(new { error = $"No profile for tenant '{schema}'." });
            }

            profile.Name = request.Name ?? profile.Name;
            profile.DefaultPublisher = request.DefaultPublisher ?? profile.DefaultPublisher;
            profile.AllowedPublishersJson = request.AllowedPublishers is null
                ? profile.AllowedPublishersJson
                : JsonSerializer.Serialize(request.AllowedPublishers);
            profile.NamingConventionsJson = request.NamingConventionsJson ?? profile.NamingConventionsJson;
            profile.WriteScopeJson = request.WriteScopeJson ?? profile.WriteScopeJson;
            await repository.UpsertAsync(profile, ct);
            return Results.Ok(ProfileResponse.From(profile));
        });

        // --- Rattachement identité → tenant (F-701) --------------------------------------
        // C'est ce qui fait qu'un testeur — via Claude ou via un secret dédié — atterrit sur SON
        // tenant, donc SON environnement Dataverse, à partir de la seule identité de son jeton
        // (oid). L'identité vient du portail Entra ; on ne stocke ici que le rattachement.
        app.MapGet("/api/tenants/{schema}/identities", async (
            string schema, IdentityTenantMap map, CancellationToken ct) =>
        {
            TenantSchemaName.Validate(schema);
            var links = await map.ListForTenantAsync(schema, ct);
            return Results.Ok(links.Select(l => new { l.IdentityId, l.TenantSchema, l.CreatedAtUtc }));
        });

        app.MapPost("/api/tenants/{schema}/identities", async (
            string schema, MapIdentityRequest request, IdentityTenantMap map, TenantRegistry registry, CancellationToken ct) =>
        {
            TenantSchemaName.Validate(schema);
            if (string.IsNullOrWhiteSpace(request.IdentityId))
            {
                return Results.BadRequest(new { error = "identityId is required (the Entra object id / oid of the user or application)." });
            }

            if (!await registry.ExistsAsync(schema, ct))
            {
                return Results.NotFound(new { error = $"Tenant '{schema}' does not exist: onboard it first." });
            }

            await map.MapAsync(request.IdentityId, schema, ct);
            return Results.Ok(new { request.IdentityId, tenantSchema = schema });
        });

        app.MapDelete("/api/tenants/{schema}/identities/{identityId}", async (
            string schema, string identityId, IdentityTenantMap map, CancellationToken ct) =>
        {
            TenantSchemaName.Validate(schema);
            // Le schema est celui de l'URL : on ne detache QUE de ce client. Sans lui, retirer un
            // acces depuis la fiche d'un client coupait l'identite de tous les autres (#80).
            await map.UnmapAsync(identityId, schema, ct);
            return Results.Ok(new { identityId, unmapped = true });
        });

        // --- Suspension (cuts every write tool instantly — enforced by the MCP gate) -----
        app.MapPost("/api/tenants/{schema}/suspend", (string schema, CancellationToken ct) => ToggleSuspensionAsync(schema, true, ct));
        app.MapPost("/api/tenants/{schema}/resume", (string schema, CancellationToken ct) => ToggleSuspensionAsync(schema, false, ct));

        // #82 — ARCHIVER n'est pas SUSPENDRE. Suspendu est temporaire (impaye, incident, pause) et
        // on compte reprendre ; archive est definitif : la mission est finie, l'environnement
        // jetable est mort. Les deux coupent les ecritures ; ce qui les separe est ce qu'on en
        // attend, donc la maniere dont la console doit les presenter.
        // Pas de TimeProvider injecte : il n'est pas enregistre dans cette API, et une API minimale
        // tente alors de lier le parametre depuis la requete — 400 Bad Request, sans rapport avec
        // l'archivage. Constate en ecrivant le test.
        app.MapPost("/api/tenants/{schema}/archive", (string schema, CancellationToken ct) =>
            ToggleArchiveAsync(schema, DateTime.UtcNow, ct));

        app.MapPost("/api/tenants/{schema}/unarchive", (string schema, CancellationToken ct) =>
            ToggleArchiveAsync(schema, null, ct));

        async Task<IResult> ToggleArchiveAsync(string schema, DateTime? archivedAtUtc, CancellationToken ct)
        {
            await using var db = Db(schema);
            var repository = new ClientProfileRepository(db);
            var profile = await repository.GetAsync(ct);
            if (profile is null)
            {
                return Results.NotFound(new { error = $"No profile for tenant '{schema}'." });
            }

            // Rearchiver un client deja archive ne doit pas reecrire sa date : « depuis quand ? »
            // perdrait son sens des le premier double-clic.
            if (archivedAtUtc is not null && profile.ArchivedAtUtc is not null)
            {
                return Results.Ok(new { schema, archivedAtUtc = profile.ArchivedAtUtc });
            }

            profile.ArchivedAtUtc = archivedAtUtc;
            await repository.UpsertAsync(profile, ct);
            return Results.Ok(new { schema, archivedAtUtc });
        }

        async Task<IResult> ToggleSuspensionAsync(string schema, bool suspended, CancellationToken ct)
        {
            await using var db = Db(schema);
            var repository = new ClientProfileRepository(db);
            var profile = await repository.GetAsync(ct);
            if (profile is null)
            {
                return Results.NotFound(new { error = $"No profile for tenant '{schema}'." });
            }

            profile.IsSuspended = suspended;
            await repository.UpsertAsync(profile, ct);
            return Results.Ok(new { schema, isSuspended = suspended });
        }

        // --- Publishers (sync from the Dataverse environment) ----------------------------
        app.MapPost("/api/tenants/{schema}/publishers/sync", async (
            string schema, DataverseConnectionOptions hostOptions, CancellationToken ct) =>
        {
            var (options, error) = await ResolveDataverseOptionsAsync(schema, hostOptions, ct);
            if (options is null)
            {
                return Results.Problem(error, statusCode: StatusCodes.Status424FailedDependency);
            }

            try
            {
                using var gateway = new ServiceClientDataverseGateway(options);
                var publishers = await gateway.ListPublishersAsync(ct);
                return Results.Ok(publishers.Select(p => new { p.UniqueName, p.FriendlyName, p.Prefix, p.IsDataverseDefault }));
            }
            catch (DataverseGatewayException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
            }
        });

        // --- Monitoring: runs, locks (cadrage §10.2) -------------------------------------
        app.MapGet("/api/tenants/{schema}/runs", async (string schema, CancellationToken ct) =>
        {
            await using var db = Db(schema);
            var runs = await new RunRepository(db).ListAsync(state: null, ct);
            return Results.Ok(runs
                .OrderByDescending(r => r.UpdatedAtUtc)
                .Select(r => new
                {
                    r.Id, r.WorkItemId, Type = r.Type.ToString(), State = r.State.ToString(),
                    r.Summary, r.FixSolutionUniqueName, r.CreatedAtUtc, r.UpdatedAtUtc, r.ClosedAtUtc,
                }));
        });

        app.MapGet("/api/tenants/{schema}/locks", async (string schema, CancellationToken ct) =>
        {
            await using var db = Db(schema);
            var now = DateTime.UtcNow;
            var locks = await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(
                db.ComponentLocks, ct);
            return Results.Ok(locks
                .OrderBy(l => l.ExpiresAtUtc)
                .Select(l => new
                {
                    l.ComponentType, l.ComponentId, l.RunId, l.WorkItemId, l.AcquiredAtUtc, l.ExpiresAtUtc,
                    IsExpired = l.ExpiresAtUtc <= now,
                }));
        });

        // --- Usage: monthly counters + CSV export (cadrage §10.3, MVP facturation) --------
        app.MapGet("/api/tenants/{schema}/usage", async (string schema, string? month, CancellationToken ct) =>
        {
            var rows = await UsageRowsAsync(schema, month, ct);
            return rows is null
                ? Results.BadRequest(new { error = "month must be yyyy-MM." })
                : Results.Ok(rows);
        });

        app.MapGet("/api/tenants/{schema}/usage/export", async (string schema, string? month, CancellationToken ct) =>
        {
            var rows = await UsageRowsAsync(schema, month, ct);
            if (rows is null)
            {
                return Results.BadRequest(new { error = "month must be yyyy-MM." });
            }

            var csv = new System.Text.StringBuilder("tenant;month;kind;unit;calls;quantity\n");
            foreach (var row in rows)
            {
                csv.AppendLine(string.Join(';', schema, row.Month, row.Kind, row.Unit, row.Calls,
                    row.Quantity.ToString(System.Globalization.CultureInfo.InvariantCulture)));
            }

            return Results.File(
                System.Text.Encoding.UTF8.GetBytes(csv.ToString()), "text/csv",
                $"usage-{schema}-{rows.FirstOrDefault()?.Month ?? month ?? "all"}.csv");
        });

        // Monthly consumption report (F-403): Markdown, ready to attach to the invoice.
        app.MapGet("/api/tenants/{schema}/usage/report", async (string schema, string? month, CancellationToken ct) =>
        {
            var rows = await UsageRowsAsync(schema, month, ct);
            if (rows is null)
            {
                return Results.BadRequest(new { error = "month must be yyyy-MM." });
            }

            var period = rows.FirstOrDefault()?.Month ?? month ?? "toutes périodes";
            var report = new System.Text.StringBuilder();
            report.AppendLine($"# Rapport de consommation — {schema} — {period}");
            report.AppendLine();
            report.AppendLine($"Généré le {DateTime.UtcNow:yyyy-MM-dd HH:mm} UTC par la console D365ConsultantAgent (base : `ff_usage`, corrélée tenant → ticket → run).");
            report.AppendLine();
            report.AppendLine("## Totaux par nature");
            report.AppendLine();
            report.AppendLine("| Nature | Unité | Appels | Quantité |");
            report.AppendLine("|---|---|---|---|");
            foreach (var row in rows)
            {
                report.AppendLine($"| {row.Kind} | {row.Unit} | {row.Calls} | {row.Quantity.ToString(System.Globalization.CultureInfo.InvariantCulture)} |");
            }

            if (rows.Count == 0)
            {
                report.AppendLine("| — | — | 0 | 0 |");
            }

            report.AppendLine();
            report.AppendLine("## Détail par ticket");
            report.AppendLine();
            report.AppendLine("| Ticket | Nature | Unité | Appels | Quantité |");
            report.AppendLine("|---|---|---|---|---|");
            foreach (var detail in await UsagePerWorkItemAsync(schema, month, ct) ?? [])
            {
                report.AppendLine($"| {detail.WorkItemId} | {detail.Kind} | {detail.Unit} | {detail.Calls} | {detail.Quantity.ToString(System.Globalization.CultureInfo.InvariantCulture)} |");
            }

            return Results.File(
                System.Text.Encoding.UTF8.GetBytes(report.ToString()), "text/markdown",
                $"usage-{schema}-{period}.md");
        });

        async Task<IReadOnlyList<WorkItemUsageRow>?> UsagePerWorkItemAsync(string schema, string? month, CancellationToken ct)
        {
            var rows = await UsageRecordsAsync(schema, month, ct);
            return rows?
                .GroupBy(u => new { WorkItemId = u.WorkItemId ?? "—", Kind = u.Kind.ToString(), u.Unit })
                .OrderBy(g => g.Key.WorkItemId).ThenBy(g => g.Key.Kind)
                .Select(g => new WorkItemUsageRow(g.Key.WorkItemId, g.Key.Kind, g.Key.Unit, g.Count(), g.Sum(u => u.Quantity)))
                .ToList();
        }

        async Task<IReadOnlyList<UsageRecord>?> UsageRecordsAsync(string schema, string? month, CancellationToken ct)
        {
            DateTime? from = null, to = null;
            if (!string.IsNullOrWhiteSpace(month))
            {
                if (!DateTime.TryParseExact(month + "-01", "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture,
                        System.Globalization.DateTimeStyles.AssumeUniversal | System.Globalization.DateTimeStyles.AdjustToUniversal, out var start))
                {
                    return null;
                }

                from = start;
                to = start.AddMonths(1);
            }

            await using var db = Db(schema);
            var query = db.UsageRecords.AsQueryable();
            if (from is not null)
            {
                query = query.Where(u => u.OccurredAtUtc >= from && u.OccurredAtUtc < to);
            }

            return await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.ToListAsync(query, ct);
        }

        async Task<IReadOnlyList<UsageRow>?> UsageRowsAsync(string schema, string? month, CancellationToken ct)
        {
            var records = await UsageRecordsAsync(schema, month, ct);
            return records?
                .GroupBy(u => new { Month = u.OccurredAtUtc.ToString("yyyy-MM"), Kind = u.Kind.ToString(), u.Unit })
                .OrderBy(g => g.Key.Month).ThenBy(g => g.Key.Kind)
                .Select(g => new UsageRow(g.Key.Month, g.Key.Kind, g.Key.Unit, g.Count(), g.Sum(u => u.Quantity)))
                .ToList();
        }

        // --- Publisher creation (arbitrage #6: console operation, never an agent tool) ----
        // F-703 étape 4a — lister les éditeurs de l'env pour EN SÉLECTIONNER un (onboarding).
        app.MapGet("/api/tenants/{schema}/publishers", async (
            string schema, DataverseConnectionOptions hostOptions, CancellationToken ct) =>
        {
            var (options, error) = await ResolveDataverseOptionsAsync(schema, hostOptions, ct);
            if (options is null)
            {
                return Results.Problem(error, statusCode: StatusCodes.Status424FailedDependency);
            }

            try
            {
                using var gateway = new ServiceClientDataverseGateway(options);
                var publishers = await gateway.ListPublishersAsync(ct);
                return Results.Ok(publishers.Select(p => new
                {
                    p.UniqueName, p.FriendlyName, p.Prefix, p.IsDataverseDefault,
                }));
            }
            catch (DataverseGatewayException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
            }
        });

        // F-703 étape 4b — SÉLECTIONNER un éditeur existant : défaut + liste blanche du profil.
        app.MapPut("/api/tenants/{schema}/publishers/default", async (
            string schema, SelectPublisherRequest request, DataverseConnectionOptions hostOptions, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.UniqueName))
            {
                return Results.BadRequest(new { error = "uniqueName is required." });
            }

            var (options, error) = await ResolveDataverseOptionsAsync(schema, hostOptions, ct);
            if (options is null)
            {
                return Results.Problem(error, statusCode: StatusCodes.Status424FailedDependency);
            }

            try
            {
                using var gateway = new ServiceClientDataverseGateway(options);
                var publishers = await gateway.ListPublishersAsync(ct);
                var match = publishers.FirstOrDefault(p =>
                    string.Equals(p.UniqueName, request.UniqueName, StringComparison.OrdinalIgnoreCase));
                if (match is null)
                {
                    return Results.NotFound(new { error = $"Publisher '{request.UniqueName}' n'existe pas dans l'environnement." });
                }

                await using var db = Db(schema);
                var repository = new ClientProfileRepository(db);
                var profile = await repository.GetAsync(ct);
                if (profile is null)
                {
                    return Results.NotFound(new { error = $"No profile for tenant '{schema}'." });
                }

                var whitelist = string.IsNullOrWhiteSpace(profile.AllowedPublishersJson)
                    ? []
                    : JsonSerializer.Deserialize<List<string>>(profile.AllowedPublishersJson)!;
                if (!whitelist.Contains(match.UniqueName, StringComparer.OrdinalIgnoreCase))
                {
                    whitelist.Add(match.UniqueName);
                }

                profile.AllowedPublishersJson = JsonSerializer.Serialize(whitelist);
                profile.DefaultPublisher = match.UniqueName;
                await repository.UpsertAsync(profile, ct);

                return Results.Ok(new { schema, defaultPublisher = match.UniqueName, match.Prefix });
            }
            catch (DataverseGatewayException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
            }
        });

        app.MapPost("/api/tenants/{schema}/publishers", async (
            string schema, CreatePublisherRequest request, DataverseConnectionOptions hostOptions, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.UniqueName) || string.IsNullOrWhiteSpace(request.Prefix))
            {
                return Results.BadRequest(new { error = "uniqueName and prefix are required." });
            }

            var (options, error) = await ResolveDataverseOptionsAsync(schema, hostOptions, ct);
            if (options is null)
            {
                return Results.Problem(error, statusCode: StatusCodes.Status424FailedDependency);
            }

            try
            {
                using var gateway = new ServiceClientDataverseGateway(options);
                var id = await gateway.CreatePublisherAsync(new DataversePublisherSpec(
                    request.UniqueName,
                    request.FriendlyName ?? request.UniqueName,
                    request.Prefix,
                    request.OptionValuePrefix ?? Random.Shared.Next(10000, 99999)), ct);

                // The new publisher joins the tenant's whitelist (and becomes the default when none).
                await using var db = Db(schema);
                var repository = new ClientProfileRepository(db);
                var profile = await repository.GetAsync(ct);
                if (profile is not null)
                {
                    var whitelist = string.IsNullOrWhiteSpace(profile.AllowedPublishersJson)
                        ? []
                        : JsonSerializer.Deserialize<List<string>>(profile.AllowedPublishersJson)!;
                    if (!whitelist.Contains(request.UniqueName, StringComparer.OrdinalIgnoreCase))
                    {
                        whitelist.Add(request.UniqueName);
                    }

                    profile.AllowedPublishersJson = JsonSerializer.Serialize(whitelist);
                    profile.DefaultPublisher ??= request.UniqueName;
                    await repository.UpsertAsync(profile, ct);
                }

                return Results.Created($"/api/tenants/{schema}/publishers", new { id, request.UniqueName, request.Prefix });
            }
            catch (DataverseGatewayException ex)
            {
                return Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway);
            }
        });

        // --- Connections: pointers only, test, rotation ----------------------------------
        app.MapPut("/api/tenants/{schema}/connections", async (
            string schema, JsonElement body, CancellationToken ct) =>
        {
            var json = body.GetRawText();
            if (SecretValuePattern.IsMatch(json))
            {
                return Results.BadRequest(new
                {
                    error = "Secret values are never stored (I9): provide secret POINTERS (secretRef / patSecretRef " +
                            "naming a Key Vault or user-secrets entry), not password/clientSecret/pat fields.",
                });
            }

            await using var db = Db(schema);
            var repository = new ClientProfileRepository(db);
            var profile = await repository.GetAsync(ct);
            if (profile is null)
            {
                return Results.NotFound(new { error = $"No profile for tenant '{schema}'." });
            }

            profile.ConnectionsJson = json;
            await repository.UpsertAsync(profile, ct);
            return Results.Ok(new { schema, connections = body });
        });

        app.MapPost("/api/tenants/{schema}/connections/test", async (
            string schema, TestConnectionRequest request, DataverseConnectionOptions hostOptions, CancellationToken ct) =>
        {
            if (string.Equals(request.Target, "dataverse", StringComparison.OrdinalIgnoreCase))
            {
                var (options, error) = await ResolveDataverseOptionsAsync(schema, hostOptions, ct);
                if (options is null)
                {
                    return Results.Ok(new { ok = false, error });
                }

                try
                {
                    using var gateway = new ServiceClientDataverseGateway(options);
                    var info = await gateway.GetEnvironmentInfoAsync(ct);
                    return Results.Ok(new { ok = true, organization = info.FriendlyName, info.Url });
                }
                catch (DataverseGatewayException ex)
                {
                    return Results.Ok(new { ok = false, error = ex.Message });
                }
            }

            if (string.Equals(request.Target, "ado", StringComparison.OrdinalIgnoreCase))
            {
                return Results.Ok(await TestAdoAsync(schema, ct));
            }

            return Results.BadRequest(new { error = "target must be 'dataverse' or 'ado'." });
        });

        // Les états que le process Azure DevOps du client accepte réellement. Ce réglage était un
        // champ libre : sur le ticket 171, « Resolved » (un état Agile) a été saisi pour un projet
        // en process Basic, et la mise à jour du ticket a été rejetée en 400 à la livraison. On ne
        // propose donc que des valeurs valides plutôt que de compter sur la mémoire de l'exploitant.
        app.MapGet("/api/tenants/{schema}/ado/states", async (string schema, CancellationToken ct) =>
            Results.Ok(await AdoStatesAsync(schema, ct)));

        // F-707 : les dépôts du projet Azure DevOps du client, pour que la console propose une
        // **liste** plutôt qu'une saisie libre — même règle que les états de livraison, où le champ
        // libre avait produit un « Resolved » invalide et cassé une livraison.
        app.MapGet("/api/tenants/{schema}/ado/repos", async (string schema, CancellationToken ct) =>
            Results.Ok(await AdoReposAsync(schema, ct)));

        // #62 — le prérequis d'annuaire qu'un consultant découvre autrement à ses dépens.
        //
        // Constaté le 30/07/2026 en câblant le runner mince : obtenir un jeton heurte trois refus
        // Entra successifs, tous exacts et aucun actionnable. Le troisième — AADSTS650057, « liste
        // des ressources valides : (vide) » — vient de ce qu'Azure CLI n'est pas **client autorisé**
        // de l'API D365ConsultantAgent. C'est une configuration d'annuaire, faite une fois, par un
        // administrateur. Le produit ne peut pas la poser à sa place ; il peut en revanche cesser de
        // la laisser découvrir au milieu d'un ticket.
        app.MapGet("/api/runner/prerequisites", (IConfiguration configuration) =>
        {
            var clientId = configuration["AzureAd:ClientId"];
            var configured = !string.IsNullOrWhiteSpace(clientId);

            return Results.Ok(new
            {
                ok = configured,
                scope = configured ? $"api://{clientId}/.default" : null,
                azureCliAppId = AzureCliAppId,
                // Le geste, pas seulement le constat : un prérequis sans mode d'emploi se
                // rediagnostique à chaque fois.
                howTo = configured
                    ? "Portail Entra → App registrations → l'application D365ConsultantAgent → Expose an API → "
                      + $"Add a client application → {AzureCliAppId} (Microsoft Azure CLI), cocher la portée "
                      + "mcp:tools. Sans cela, le jeton du runner est refusé (AADSTS650057) avant même "
                      + "d'atteindre D365ConsultantAgent."
                    : "AzureAd:ClientId n'est pas configuré sur cette instance : le runner ne peut pas "
                      + "demander de jeton tant que l'application n'est pas déclarée.",
                verify = configured
                    ? $"az login --scope api://{clientId}/.default --tenant <votre annuaire>"
                    : null,
            });
        });

        app.MapPost("/api/tenants/{schema}/connections/rotate", async (
            string schema, RotateSecretRequest request, CancellationToken ct) =>
        {
            await using var db = Db(schema);
            var repository = new ClientProfileRepository(db);
            var profile = await repository.GetAsync(ct);
            if (profile is null)
            {
                return Results.NotFound(new { error = $"No profile for tenant '{schema}'." });
            }

            var connections = string.IsNullOrWhiteSpace(profile.ConnectionsJson)
                ? new Dictionary<string, JsonElement>()
                : JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(profile.ConnectionsJson)!;

            if (!string.IsNullOrWhiteSpace(request.DataverseSecretRef))
            {
                connections["dataverse"] = PatchPointer(connections.GetValueOrDefault("dataverse"), "secretRef", request.DataverseSecretRef);
            }

            if (!string.IsNullOrWhiteSpace(request.AdoPatSecretRef))
            {
                connections["ado"] = PatchPointer(connections.GetValueOrDefault("ado"), "patSecretRef", request.AdoPatSecretRef);
            }

            profile.ConnectionsJson = JsonSerializer.Serialize(connections);
            await repository.UpsertAsync(profile, ct);
            return Results.Ok(new { schema, rotated = new { request.DataverseSecretRef, request.AdoPatSecretRef } });
        });

        async Task<ClientProfile?> ProfileAsync(string schema, CancellationToken ct)
        {
            await using var db = Db(schema);
            return await new ClientProfileRepository(db).GetAsync(ct);
        }

        // F-604 : l'ESN de l'appelant cadre ce qu'il voit. L'éditeur (`D365ConsultantAgent.Admin`) traverse le
        // cadrage (toutes les ESN) ; sinon l'ESN se déduit de l'annuaire Entra du jeton (`tid`) —
        // l'appelant ne la choisit pas, donc ne peut pas mentir. Pas d'ESN rattachée → aucun accès.
        async Task<(bool IsEditor, Guid? EsnId)> ResolveCallerEsnAsync(HttpContext http, EsnRegistry esns, CancellationToken ct)
        {
            // DevAuth (pas de principal, auth bypassée) ou éditeur (`D365ConsultantAgent.Admin`) → accès total,
            // au-dessus du cadrage par ESN.
            if (http.User.Identity?.IsAuthenticated != true || http.User.IsInRole(ConsoleRoles.D365ConsultantAgentAdmin))
            {
                return (true, null);
            }

            // Annuaire unique (ADR-015) : l'ESN d'un admin/consultant vient de son **rattachement**
            // (oid → ESN), pas du tid — tous partagent l'annuaire de l'éditeur.
            var oid = http.User.FindFirst("http://schemas.microsoft.com/identity/claims/objectidentifier")?.Value
                ?? http.User.FindFirst("oid")?.Value;
            var esn = await esns.FindEsnByIdentityAsync(oid, ct);

            // Repli **fédéré** optionnel : le tid désigne l'ESN (mode multi-annuaire, ADR-013).
            if (esn is null && config.GetValue("D365ConsultantAgent:Federated:Enabled", false))
            {
                var tid = http.User.FindFirst("http://schemas.microsoft.com/identity/claims/tenantid")?.Value
                    ?? http.User.FindFirst("tid")?.Value;
                esn = await esns.FindByEntraTenantAsync(tid, ct);
            }

            return (false, esn?.Id);
        }

        // F-605 : les secrets du client se résolvent depuis le **coffre de son ESN** quand elle en a
        // un (l'URI vient de l'entité ESN, jamais de l'appelant → isolation) ; sinon config d'hôte.
        async Task<ISecretResolver> SecretsForAsync(string schema, CancellationToken ct)
        {
            var configResolver = InstanceSecretResolver.Wrap(config, new ConfigurationSecretResolver(config));
            var esnId = await esnRegistry.FindEsnIdForTenantAsync(schema, ct);
            if (esnId is null)
            {
                return configResolver;
            }

            var vault = (await esnRegistry.ListAsync(ct)).FirstOrDefault(e => e.Id == esnId)?.KeyVaultUri;
            return string.IsNullOrWhiteSpace(vault) ? configResolver : new KeyVaultSecretResolver(vault, configResolver);
        }

        async Task<(DataverseConnectionOptions? Options, string? Error)> ResolveDataverseOptionsAsync(
            string schema, DataverseConnectionOptions hostOptions, CancellationToken ct)
        {
            var profile = await ProfileAsync(schema, ct);
            var tenantOptions = TenantConnectionsReader.ReadDataverse(profile?.ConnectionsJson, await SecretsForAsync(schema, ct));
            if (tenantOptions is not null)
            {
                return (tenantOptions, null);
            }

            if (!string.IsNullOrWhiteSpace(hostOptions.Url))
            {
                return (hostOptions, null);
            }

            return (null, "No Dataverse connection: neither the tenant's connections (profile) nor the host 'Dataverse' section is configured.");
        }

        async Task<object> TestAdoAsync(string schema, CancellationToken ct)
        {
            var profile = await ProfileAsync(schema, ct);
            var ado = TenantConnectionsReader.ReadAdo(profile?.ConnectionsJson, await SecretsForAsync(schema, ct));
            if (ado is null)
            {
                return new { ok = false, error = "No ADO connection in the tenant's connections (orgUrl/project/repo + patSecretRef)." };
            }

            try
            {
                using var http = new HttpClient();
                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"{ado.OrgUrl.TrimEnd('/')}/{ado.Project}/_apis/git/repositories/{ado.Repo}?api-version=7.1");
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                    "Basic", Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($":{await ado.PatProvider(ct)}")));
                using var response = await http.SendAsync(request, ct);
                return response.IsSuccessStatusCode
                    ? new { ok = true, error = (string?)null }
                    : new { ok = false, error = (string?)$"Azure DevOps answered {(int)response.StatusCode}." };
            }
            catch (HttpRequestException ex)
            {
                return new { ok = false, error = (string?)ex.Message };
            }
        }

        // Intersection des états sur TOUS les types de work item du projet : le réglage s'applique à
        // n'importe quel ticket, donc n'offrir qu'un état que certains types refusent reproduirait
        // exactement le piège du 171. En Basic → To Do / Doing / Done ; en Agile → New / Active /
        // Closed (Resolved n'existe pas sur les Task, il est donc écarté à juste titre).
        async Task<object> AdoStatesAsync(string schema, CancellationToken ct)
        {
            var profile = await ProfileAsync(schema, ct);
            var ado = TenantConnectionsReader.ReadAdo(profile?.ConnectionsJson, await SecretsForAsync(schema, ct));
            if (ado is null)
            {
                return new { ok = false, states = Array.Empty<string>(), error = "Configurez d'abord la connexion Azure DevOps." };
            }

            try
            {
                using var http = new HttpClient();
                var baseUrl = $"{ado.OrgUrl.TrimEnd('/')}/{ado.Project}/_apis/wit/workitemtypes?api-version=7.1";
                using var request = new HttpRequestMessage(HttpMethod.Get, baseUrl);
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                    "Basic", Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($":{await ado.PatProvider(ct)}")));
                using var response = await http.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode)
                {
                    return new { ok = false, states = Array.Empty<string>(), error = $"Azure DevOps a répondu {(int)response.StatusCode}." };
                }

                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var perType = ParseWorkItemTypeStates(document.RootElement);

                // Tout projet embarque des types SYSTÈME (Code Review Request, Feedback Request,
                // Test Case, Shared Steps…) : ils ne sont pas « désactivés », mais leurs états n'ont
                // rien à voir avec ceux d'un ticket (Requested/Closed, Design/Ready/Closed…). Les
                // inclure dans l'intersection la vidait à coup sûr, sur n'importe quel projet — c'est
                // ce qui empêchait la liste d'apparaître le 27/07. Azure DevOps les regroupe dans une
                // catégorie dédiée : on la lui demande plutôt que de deviner des noms.
                var hidden = await FetchHiddenTypeNamesAsync(http, ado, ct);
                if (hidden.Count > 0)
                {
                    perType = perType.Where(t => !hidden.Contains(t.Name)).ToList();
                }

                if (perType.Count == 0)
                {
                    return new { ok = false, states = Array.Empty<string>(), error = "Aucun type de ticket lisible dans ce projet." };
                }

                // La liste des types ne porte pas toujours les états (cela dépend du process et de la
                // version d'API). Plutôt que d'en dépendre, on va les chercher type par type sur
                // l'endpoint dédié quand ils manquent — c'est ce qui empêchait la liste de s'afficher.
                foreach (var type in perType.Where(t => t.States.Count == 0).ToList())
                {
                    var states = await FetchTypeStatesAsync(http, ado, type.Name, ct);
                    perType[perType.IndexOf(type)] = (type.Name, states);
                }

                var common = CommonWorkItemStates(perType.Select(t => t.States));
                return common.Count == 0
                    ? new { ok = false, states = Array.Empty<string>(), error = "Aucun état commun à tous les types de ticket de ce projet." }
                    : new { ok = true, states = common, error = (string?)null };
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException)
            {
                return new { ok = false, states = Array.Empty<string>(), error = (string?)ex.Message };
            }
        }

        async Task<object> AdoReposAsync(string schema, CancellationToken ct)
        {
            var profile = await ProfileAsync(schema, ct);
            var ado = TenantConnectionsReader.ReadAdo(profile?.ConnectionsJson, await SecretsForAsync(schema, ct));
            if (ado is null)
            {
                return new { ok = false, repos = Array.Empty<object>(), error = "Configurez d'abord la connexion Azure DevOps." };
            }

            try
            {
                using var http = new HttpClient();
                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"{ado.OrgUrl.TrimEnd('/')}/{ado.Project}/_apis/git/repositories?api-version=7.1");
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                    "Basic", Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($":{await ado.PatProvider(ct)}")));

                using var response = await http.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode)
                {
                    return new { ok = false, repos = Array.Empty<object>(), error = $"Azure DevOps a répondu {(int)response.StatusCode}." };
                }

                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                var repos = document.RootElement.TryGetProperty("value", out var value) && value.ValueKind == JsonValueKind.Array
                    ? value.EnumerateArray()
                        .Select(r => new
                        {
                            name = r.TryGetProperty("name", out var n) ? n.GetString() : null,
                            // La branche par défaut du dépôt évite de proposer « main » à un client
                            // dont le tronc s'appelle autrement.
                            defaultBranch = r.TryGetProperty("defaultBranch", out var b)
                                ? b.GetString()?.Replace("refs/heads/", string.Empty)
                                : null,
                        })
                        .Where(r => !string.IsNullOrWhiteSpace(r.name))
                        .OrderBy(r => r.name, StringComparer.OrdinalIgnoreCase)
                        .ToArray()
                    : [];

                return new { ok = true, repos, error = (string?)null };
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException)
            {
                return new { ok = false, repos = Array.Empty<object>(), error = (string?)ex.Message };
            }
        }

        static async Task<HashSet<string>> FetchHiddenTypeNamesAsync(
            HttpClient http, TenantAdoConnection ado,
            CancellationToken ct)
        {
            try
            {
                using var request = new HttpRequestMessage(
                    HttpMethod.Get,
                    $"{ado.OrgUrl.TrimEnd('/')}/{ado.Project}/_apis/wit/workitemtypecategories?api-version=7.1");
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                    "Basic", Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($":{await ado.PatProvider(ct)}")));

                using var response = await http.SendAsync(request, ct);
                if (!response.IsSuccessStatusCode)
                {
                    return [];
                }

                using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
                return HiddenWorkItemTypeNames(document.RootElement);
            }
            catch (Exception ex) when (ex is HttpRequestException or JsonException)
            {
                // Catégories illisibles : on garde tous les types. L'intersection sera peut-être
                // vide, et la console le dira — plutôt que d'exclure des types au jugé.
                return [];
            }
        }

        static async Task<IReadOnlyList<string>> FetchTypeStatesAsync(
            HttpClient http, TenantAdoConnection ado,
            string typeName, CancellationToken ct)
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                $"{ado.OrgUrl.TrimEnd('/')}/{ado.Project}/_apis/wit/workitemtypes/{Uri.EscapeDataString(typeName)}/states?api-version=7.1");
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue(
                "Basic", Convert.ToBase64String(System.Text.Encoding.ASCII.GetBytes($":{await ado.PatProvider(ct)}")));

            using var response = await http.SendAsync(request, ct);
            if (!response.IsSuccessStatusCode)
            {
                return [];
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
            return ReadStateNames(document.RootElement, "value");
        }

        // SPA routing: any non-API path falls back to the console shell. Registered last so it
        // never shadows an /api route.
        if (File.Exists(Path.Combine(app.Environment.WebRootPath ?? "wwwroot", "index.html")))
        {
            app.MapFallbackToFile("index.html");
        }

        return app;
    }

    /// <summary>
    /// Types de work item d'un projet et, **si la réponse les porte**, leurs états — depuis
    /// <c>_apis/wit/workitemtypes</c>.
    ///
    /// <para>Cette liste ne contient pas toujours les états : cela dépend du process et de la version
    /// d'API. En dépendre laissait la console retomber en saisie libre sans rien dire (constaté le
    /// 27/07 sur un projet en process Basic). L'appelant complète donc les types revenus sans états
    /// par l'endpoint dédié <c>/workitemtypes/{type}/states</c>.</para>
    ///
    /// <para>Les types désactivés sont écartés : ils ne peuvent porter aucun ticket, donc contraindre
    /// l'intersection avec leurs états n'aurait pas de sens.</para>
    /// </summary>
    public static List<(string Name, IReadOnlyList<string> States)> ParseWorkItemTypeStates(JsonElement workItemTypesResponse)
    {
        if (!workItemTypesResponse.TryGetProperty("value", out var types) || types.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return types.EnumerateArray()
            .Where(t => !(t.TryGetProperty("isDisabled", out var disabled)
                && disabled.ValueKind == JsonValueKind.True))
            .Select(t => (
                Name: t.TryGetProperty("name", out var name) ? name.GetString() ?? string.Empty : string.Empty,
                States: ReadStateNames(t, "states")))
            .Where(t => !string.IsNullOrWhiteSpace(t.Name))
            .ToList();
    }

    /// <summary>
    /// Noms des types de work item **système** d'un projet, depuis
    /// <c>_apis/wit/workitemtypecategories</c>.
    ///
    /// <para>Azure DevOps range dans <c>Microsoft.HiddenCategory</c> les types qu'un utilisateur ne
    /// crée jamais depuis un tableau : demandes de revue de code, retours, cas et plans de test,
    /// étapes partagées. Ils ne portent aucun ticket de TMA et leurs états sont sans rapport
    /// (<c>Requested</c>, <c>Design</c>, <c>Inactive</c>…) : les laisser peser sur les états communs
    /// vidait la liste sur <b>tout</b> projet, quel que soit le process.</para>
    /// </summary>
    public static HashSet<string> HiddenWorkItemTypeNames(JsonElement categoriesResponse)
    {
        var hidden = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (!categoriesResponse.TryGetProperty("value", out var categories) || categories.ValueKind != JsonValueKind.Array)
        {
            return hidden;
        }

        foreach (var category in categories.EnumerateArray())
        {
            if (!category.TryGetProperty("referenceName", out var reference)
                || !string.Equals(reference.GetString(), "Microsoft.HiddenCategory", StringComparison.OrdinalIgnoreCase)
                || !category.TryGetProperty("workItemTypes", out var types)
                || types.ValueKind != JsonValueKind.Array)
            {
                continue;
            }

            foreach (var type in types.EnumerateArray())
            {
                if (type.TryGetProperty("name", out var name) && name.GetString() is { Length: > 0 } value)
                {
                    hidden.Add(value);
                }
            }
        }

        return hidden;
    }

    /// <summary>Noms des états d'un tableau JSON <paramref name="property"/>, dans l'ordre reçu.</summary>
    private static IReadOnlyList<string> ReadStateNames(JsonElement element, string property)
    {
        if (!element.TryGetProperty(property, out var states) || states.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        return states.EnumerateArray()
            .Select(s => s.TryGetProperty("name", out var name) ? name.GetString() : null)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!)
            .ToList();
    }

    /// <summary>
    /// États communs à **tous** les types de work item d'un projet. Le réglage de livraison
    /// s'applique à n'importe quel ticket : proposer un état que certains types refusent
    /// reproduirait le rejet 400 du ticket 171. En process Agile, « Resolved » n'existe pas sur les
    /// Task et se trouve donc écarté à juste titre.
    ///
    /// <para>L'ordre du premier type est conservé : c'est celui du process (à faire → en cours →
    /// terminé), bien plus lisible qu'un tri alphabétique. Un type dont les états n'ont pas pu être
    /// lus est ignoré plutôt que de vider l'intersection — mieux vaut une liste un peu large qu'une
    /// liste vide qui renvoie l'exploitant à la saisie libre.</para>
    /// </summary>
    public static IReadOnlyList<string> CommonWorkItemStates(IEnumerable<IReadOnlyList<string>> perTypeStates)
    {
        var known = perTypeStates.Where(states => states.Count > 0).ToList();

        return known.Count == 0
            ? []
            : known[0].Where(state => known.All(states => states.Contains(state, StringComparer.Ordinal))).ToList();
    }

    /// <summary>
    /// Nom affichable et adresse de l'appelant, pour le menu compte de la console.
    /// </summary>
    /// <remarks>
    /// Easy Auth ne garantit aucun de ces claims : selon le type de compte (membre, invité,
    /// application) l'un ou l'autre manque. On essaie donc plusieurs formes par ordre de
    /// lisibilité décroissante, et on accepte de ne rien trouver — un menu compte sans nom se
    /// dégrade proprement, alors qu'un `oid` brut affiché comme identité ne veut rien dire pour
    /// l'utilisateur. Aucun repli sur une valeur inventée.
    /// </remarks>
    public static (string? Name, string? Email) DescribeCaller(ClaimsPrincipal user)
    {
        var email = First(user,
            "preferred_username",
            ClaimTypes.Upn,
            ClaimTypes.Email,
            "email",
            "emails");

        var name = First(user,
            "name",
            ClaimTypes.Name,
            ClaimTypes.GivenName);

        // Un nom identique à l'adresse n'apporte rien : autant n'afficher que l'adresse, une fois.
        if (name is not null && string.Equals(name, email, StringComparison.OrdinalIgnoreCase))
        {
            name = null;
        }

        return (name, email);

        static string? First(ClaimsPrincipal user, params string[] types) => types
            .Select(type => user.FindFirst(type)?.Value)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value));
    }

    private static JsonElement PatchPointer(JsonElement section, string property, string value)
    {
        var map = section.ValueKind == JsonValueKind.Object
            ? section.EnumerateObject().ToDictionary(p => p.Name, p => p.Value)
            : [];
        using var patched = JsonDocument.Parse(JsonSerializer.Serialize(value));
        map[property] = patched.RootElement.Clone();
        using var document = JsonDocument.Parse(JsonSerializer.Serialize(map));
        return document.RootElement.Clone();
    }

    /// <summary>Identifiant public et stable de Microsoft Azure CLI (premiere partie Microsoft).</summary>
    private const string AzureCliAppId = "04b07795-8ddb-461a-bbee-02f9e1bf7b46";
}

public sealed record UpsertEsnRequest(
    string Name,
    string? EntraTenantId,
    string? NamingConventionsJson,
    string? KeyVaultUri = null,
    string? BlobContainer = null,
    string? DatabaseName = null);

public sealed record MapIdentityRequest(string IdentityId);

/// <summary>F-1005 : rattachement d'une identité (oid / email) à une ESN côté console.</summary>
public sealed record MapEsnIdentityRequest(string IdentityId, string? DisplayName);

/// <summary>F-1006 : inviter l'admin d'une ESN à la console par son email.</summary>
public sealed record InviteEsnAdminRequest(string Email);

/// <summary>Rattachement d'un client existant à une ESN (+ son code d'environnement).</summary>
public sealed record AttachTenantRequest(Guid? EsnId, string? EnvCode, string? DataverseOrgId);

public sealed record CreateTenantRequest(
    string Schema, string DisplayName, string? DefaultPublisher, string[]? AllowedPublishers,
    Guid? EsnId = null, string? EnvCode = null, string? DataverseOrgId = null);

public sealed record UpdateProfileRequest(
    string? Name,
    string? DefaultPublisher,
    string[]? AllowedPublishers,
    string? NamingConventionsJson,
    string? WriteScopeJson);

public sealed record TestConnectionRequest(string Target);

public sealed record CreatePublisherRequest(string UniqueName, string? FriendlyName, string Prefix, int? OptionValuePrefix);

/// <summary>F-703 : sélection d'un éditeur EXISTANT de l'environnement comme défaut du client.</summary>
public sealed record SelectPublisherRequest(string UniqueName);

/// <summary>Monthly usage aggregate (cadrage §10.3).</summary>
public sealed record UsageRow(string Month, string Kind, string Unit, int Calls, decimal Quantity);

/// <summary>Per-work-item usage detail of the consumption report (F-403).</summary>
public sealed record WorkItemUsageRow(string WorkItemId, string Kind, string Unit, int Calls, decimal Quantity);

public sealed record RotateSecretRequest(string? DataverseSecretRef, string? AdoPatSecretRef);

public sealed record ProfileResponse(
    Guid Id,
    string Name,
    string? DefaultPublisher,
    string? AllowedPublishersJson,
    string? NamingConventionsJson,
    string? WriteScopeJson,
    string? ConnectionsJson,
    bool IsSuspended)
{
    public static ProfileResponse From(ClientProfile profile) => new(
        profile.Id, profile.Name, profile.DefaultPublisher, profile.AllowedPublishersJson,
        profile.NamingConventionsJson, profile.WriteScopeJson, profile.ConnectionsJson, profile.IsSuspended);
}
