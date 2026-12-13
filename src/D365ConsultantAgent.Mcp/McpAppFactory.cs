using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Dataverse;
using D365ConsultantAgent.Jobs;
using D365ConsultantAgent.Mcp.Runner;
using D365ConsultantAgent.Mcp.Security;
using D365ConsultantAgent.Mcp.Tenancy;
using D365ConsultantAgent.Mcp.Telemetry;
using Microsoft.ApplicationInsights;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Identity.Web;
using ModelContextProtocol.AspNetCore.Authentication;
using ModelContextProtocol.Protocol;
using Serilog;

namespace D365ConsultantAgent.Mcp;

/// <summary>
/// Builds the D365ConsultantAgent MCP hosts. Two transports (invariant/architecture):
/// Streamable HTTP (stateless, one tenant per request via header) and stdio
/// (local development, single tenant from configuration). Shared by Program and
/// by the integration tests (in-process Kestrel on an ephemeral port).
/// </summary>
public static class McpAppFactory
{
    public const string ServerVersion = "0.1.0";

    private static Implementation ServerImplementation => new()
    {
        Name = "d365agent",
        Title = "D365ConsultantAgent — Dataverse ALM MCP server",
        Version = ServerVersion,
    };

    public static WebApplication BuildHttpApp(
        string[] args,
        IDictionary<string, string?>? configurationOverrides = null,
        Action<IServiceCollection>? configureAdditionalServices = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        if (configurationOverrides is not null)
        {
            builder.Configuration.AddInMemoryCollection(configurationOverrides);
        }

        builder.Services.AddSerilog();
        AddToolTelemetry(builder.Services, builder.Configuration);

        var connectionString = ReadConfiguration(builder.Configuration);
        var auth = ReadAuthOptions(builder.Configuration);
        AddAuthentication(builder.Services, builder.Configuration, auth);

        builder.Services.AddSingleton(auth);
        builder.Services.AddScoped<RequestTenantContext>();
        // Identité de l'appelant : renseignée par requête depuis les revendications du jeton,
        // reste anonyme en DevAuth. Consommée par les compteurs d'usage (ADR-008 / O9).
        builder.Services.AddScoped<RequestCallerContext>();
        builder.Services.AddScoped<ICallerContext>(p => p.GetRequiredService<RequestCallerContext>());
        builder.Services.AddScoped<ITenantContext>(provider => provider.GetRequiredService<RequestTenantContext>());
        // F-902 : journal des refus d'accès (401/403), table publique — pas de tenant à ce stade.
        builder.Services.AddSingleton(new AccessDenialLog(connectionString));
        AddArtifactStore(builder.Services, builder.Configuration);
        builder.Services.AddControlPlane(connectionString);
        // F-605 : résolveur de secrets **cadré par l'ESN du tenant courant** (scoped). Il lit dans le
        // coffre de l'ESN quand elle en a un, sinon la config d'hôte (repli) — zéro régression pour un
        // tenant sans ESN/coffre. Le tenant vient du contexte de requête, jamais de l'appelant.
        builder.Services.AddScoped<ISecretResolver>(sp => new EsnScopedSecretResolver(
            sp.GetRequiredService<ITenantContext>(),
            sp.GetRequiredService<EsnRegistry>(),
            InstanceSecretResolver.Wrap(builder.Configuration, new ConfigurationSecretResolver(builder.Configuration))));
        builder.Services.AddDataverseGateway(builder.Configuration);
        AddSnapshots(builder.Services, builder.Configuration);

        // Pour lire le document de découverte de l'autorité (métadonnée RFC 8414 servie plus bas).
        // Enregistré ICI, avec les autres services : après `builder.Build()` il serait trop tard, et
        // l'endpoint ne tomberait qu'à l'appel — pendant une découverte, donc au pire moment.
        builder.Services.AddHttpClient(nameof(AuthorizationServerMetadata));

        // Énumérations en clair sur les endpoints du runner (ADR-016) : « Bug », « JobMinutes »
        // plutôt que 0 ou 3. Un contrat numérique se lit mal en journal et se casse en silence dès
        // qu'une valeur est insérée au milieu de l'enum — la chaîne, elle, reste juste ou échoue.
        builder.Services.ConfigureHttpJsonOptions(options =>
            options.SerializerOptions.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter()));

        builder.Services
            .AddMcpServer(options => options.ServerInfo = ServerImplementation)
            .WithHttpTransport(options => options.Stateless = true)
            .WithToolsFromAssembly(serializerOptions: ToolSerializerOptions)
            .WithRequestFilters(filters =>
            {
                // Télémétrie en filtre **extérieur** (F-901) : il englobe la gate d'écriture, donc
                // observe aussi ses refus (McpException) — la base des signaux de sécurité (F-902).
                // #125 : le plus extérieur de la chaîne tools/call, donc le dernier à toucher la
                // réponse — le tampon d'environnement s'applique à TOUT ce qui sort, y compris les
                // refus de gouvernance que la télémétrie transforme en résultat d'erreur.
                filters.AddCallToolFilter(Protocol.EnvironmentStampFilter.CreateFilter());

                filters.AddCallToolFilter(ToolTelemetryFilter.CreateFilter());
                filters.AddCallToolFilter(WriteToolGate.CreateFilter(ReadWriteToolNames(builder.Configuration)));

                // Filtre **extérieur** de la chaîne tools/list : il tamponne la réponse en dernier,
                // quel que soit ce que les filtres intérieurs en ont fait. Sans lui, les clients qui
                // lisent strictement la révision 2026-07-28 rejettent le catalogue entier.
                filters.AddListToolsFilter(Protocol.ExplicitResultTypeFilter.CreateListFilter());

                // #89 : cet hôte n'annonce, et n'accepte, que ce qu'il sait faire. Sans git, aucun
                // tool exigeant une copie de travail n'a de sens ici — et le refus nomme le runner.
                if (!RunnerCapabilities.HasGit)
                {
                    filters.AddListToolsFilter(Tools.LocalWorkToolGate.CreateListFilter());
                    filters.AddCallToolFilter(Tools.LocalWorkToolGate.CreateCallFilter());
                }
            });

        configureAdditionalServices?.Invoke(builder.Services);

        var app = builder.Build();

        // Middleware **extérieur** : il enveloppe tout le pipeline pour observer le statut final et
        // journaliser les refus d'accès (F-902) — avant l'authentification, donc les 401 compris.
        app.UseMiddleware<AccessDenialMiddleware>();

        // Métadonnée de ressource **par connecteur** (#86), en MIDDLEWARE et non en endpoint : la
        // bibliothèque MCP sert ce document depuis `UseAuthentication()`, donc avant le routage —
        // un `MapGet`, même plus spécifique, ne serait jamais atteint (mesuré le 11/08).
        //
        // ⚠️ Ceci corrige le compromis pris le 22/07 : le document annonçait `resource` = l'URL du
        // SERVEUR (`…/mcp`) pour toutes les URL de connecteur, parce que seule celle-là est
        // enregistrée en Application ID URI chez Entra. Or la RFC 9728 exige que la ressource
        // annoncée soit **celle qu'on a demandée**. Claude tolérait l'écart ; Visual Studio l'applique
        // et refuse le document — « Request Uri '…/mcp' must match MCP server Uri '…/mcp/1000/client4' ».
        // Le client n'a alors plus d'identifiant, et les trois symptômes observés n'en font qu'un.
        //
        // La portée annoncée reste celle qui est **enregistrée** : chez Entra c'est le `scope` qui
        // porte l'audience du jeton, pas l'identifiant de ressource. Les deux besoins tiennent donc
        // ensemble.
        if (auth.Mode == McpAuthMode.Entra && !string.IsNullOrWhiteSpace(auth.ServerUrl))
        {
            var portee = $"api://{app.Configuration["AzureAd:ClientId"]}/{McpAuthOptions.ToolsScope}";
            var racine = auth.ServerUrl!.EndsWith("/mcp", StringComparison.Ordinal)
                ? auth.ServerUrl![..^"/mcp".Length]
                : auth.ServerUrl!;

            app.Use(async (context, next) =>
            {
                var segments = context.Request.Path.Value?.Split('/', StringSplitOptions.RemoveEmptyEntries) ?? [];
                // /.well-known/oauth-protected-resource/mcp/{esn}/{env}
                if (segments is ["..well-known" or ".well-known", "oauth-protected-resource", "mcp", var esn, var env])
                {
                    await Results.Json(new Dictionary<string, object>
                    {
                        ["resource"] = $"{racine}/mcp/{esn}/{env}",
                        ["authorization_servers"] = new[] { auth.Authority! },
                        ["bearer_methods_supported"] = new[] { "header" },
                        ["scopes_supported"] = new[] { portee },
                    }).ExecuteAsync(context);
                    return;
                }

                await next();
            });
        }

        if (auth.Mode == McpAuthMode.Entra)
        {
            app.UseAuthentication();
        }

        // Estampille l'identité une fois par requête, après authentification. En DevAuth aucune
        // revendication n'existe : le contexte reste nul et l'usage est « non attribué ».
        app.Use(async (context, next) =>
        {
            var caller = context.RequestServices.GetRequiredService<RequestCallerContext>();
            if (context.User?.Identity?.IsAuthenticated == true)
            {
                // ⚠️ Les revendications arrivent RENOMMÉES en URI WS-Federation : la bibliothèque
                // JWT traduit `oid`, `tid` et `scp` par défaut (`MapInboundClaims`). Chercher « oid »
                // seul rend donc null — mesuré le 03/08/2026 sur un vrai jeton.
                //
                // Le repli d'origine descendait alors sur `NameIdentifier`, qui EXISTE mais porte le
                // `sub` : un identifiant **par paire application/utilisateur**, différent de l'`oid`.
                // Le défaut était donc muet — il ne rendait pas null, il rendait *un autre
                // identifiant*, plausible et faux. Conséquences : aucun rattachement identité→env ne
                // pouvait correspondre, et le journal d'audit (I5) attribuait les actions à une
                // valeur que la console ne montre nulle part.
                //
                // On lit donc les deux noms, et **plus jamais** le `sub` : mieux vaut ne pas savoir
                // qui appelle que de le croire à tort.
                caller.UserId = Revendication(context.User, ClaimConstants.Oid, ClaimConstants.ObjectId);
                // Quel connecteur appelle (appid v1 / azp v2) : clé du routage par connecteur dédié.
                caller.AppId = context.User.FindFirst("appid")?.Value
                    ?? context.User.FindFirst("azp")?.Value;
                caller.UserName = context.User.FindFirst("preferred_username")?.Value
                    ?? context.User.FindFirst("name")?.Value;
                caller.EntraTenantId = Revendication(context.User, ClaimConstants.Tid, ClaimConstants.TenantId);
            }

            await next();
        });

        app.UseMiddleware<TenantResolutionMiddleware>();

        // ⚠️ Ordre du pipeline (vérifié EN LIVE le 22/07/2026) : la réécriture `/mcp/{esn}/{env}` →
        // `/mcp` doit précéder la SÉLECTION d'endpoint. Sans `UseRouting()` explicite ici, ASP.NET
        // l'insère tout en tête du pipeline : le chemin est routé AVANT la réécriture, aucun endpoint
        // ne correspond, et la requête finit en 404 vide — les tests unitaires du middleware ne
        // pouvaient pas le voir. L'authentification, elle, reste AVANT (le middleware de tenancy lit
        // l'identité) ; seule l'autorisation (par endpoint) exige le routage.
        app.UseRouting();
        if (auth.Mode == McpAuthMode.Entra)
        {
            app.UseAuthorization();
        }

        // Métadonnée de ressource **par connecteur** (#86).
        //
        // ⚠️ Ceci corrige le compromis pris le 22/07 et assumé jusqu'au 10/08 : le document annonçait
        // `resource` = l'URL du SERVEUR (`…/mcp`) pour toutes les URL de connecteur, parce que seule
        // celle-là est enregistrée en Application ID URI chez Entra. Or la RFC 9728 exige que la
        // ressource annoncée soit **celle qu'on a demandée**. Claude tolérait l'écart ; Visual Studio
        // l'applique et refuse le document — « Request Uri '…/mcp' must match MCP server Uri
        // '…/mcp/1000/client4' ». Le client n'a alors plus d'identifiant, et **les trois symptômes
        // observés n'en font qu'un** : champ absent, bouton sans effet, `Client ID is not available`.
        //
        // La portée annoncée, elle, reste celle qui est **enregistrée** : c'est le `scope` qui porte
        // l'audience du jeton chez Entra, pas l'identifiant de ressource. Les deux besoins tiennent
        // donc ensemble — le client conforme reconnaît sa ressource, et Entra délivre un jeton pour
        // une portée qu'il connaît.
        // Métadonnée du serveur d'autorisation, servie par nous parce qu'Entra ne la publie pas
        // (mesuré le 10/08/2026 : 404 sur les deux formes RFC 8414). Sans elle, un client conforme
        // se rabat sur « le serveur MCP est son propre serveur d'autorisation » et appelle
        // `/authorize` ici — 404, et l'échec ne dit rien de sa cause. Anonyme par nécessité : c'est
        // le document qu'on lit AVANT de pouvoir s'authentifier.
        if (auth.Mode == McpAuthMode.Entra && !string.IsNullOrWhiteSpace(auth.Authority))
        {
            var scope = $"api://{builder.Configuration["AzureAd:ClientId"]}/{McpAuthOptions.ToolsScope}";

            async Task<IResult> ServirMetadonnee(IHttpClientFactory fabrique, CancellationToken ct)
            {
                try
                {
                    var metadata = await AuthorizationServerMetadata.FetchAsync(
                        fabrique.CreateClient(nameof(AuthorizationServerMetadata)), auth.Authority!, scope, ct);
                    return Results.Json(metadata);
                }
                catch (Exception ex)
                {
                    // Nommer l'autorité interrogée : sans cela, le client ne verrait qu'un 502 et
                    // conclurait que NOTRE serveur est en panne.
                    return Results.Problem(
                        $"Could not read the authorization server metadata from {auth.Authority} : {ex.Message}",
                        statusCode: StatusCodes.Status502BadGateway);
                }
            }

            app.MapGet(AuthorizationServerMetadata.Path, ServirMetadonnee).AllowAnonymous();
            // Forme suffixée par le chemin du connecteur : c'est celle que sondent les clients qui
            // ont lu une ressource `/mcp/{esn}/{env}`.
            app.MapGet($"{AuthorizationServerMetadata.Path}/{{**reste}}", ServirMetadonnee).AllowAnonymous();
        }

        var mcp = app.MapMcp("/mcp");
        if (auth.Mode == McpAuthMode.Entra)
        {
            mcp.RequireAuthorization(McpAuthOptions.McpAccessPolicy);
        }

        // Gouvernance servie au runner consultant (ADR-016). L'habilitation est déjà établie par
        // TenantResolutionMiddleware sur `/runner/{esn}/{env}/…`, comme pour le connecteur MCP.
        app.MapRunnerEndpoints();

        // Sonde de disponibilité : volontairement anonyme, elle ne révèle rien d'exploitable.
        // `delivery` dit si la chaîne de livraison (rapport → commit → PR) peut fonctionner sur
        // cet hôte : elle exige `git` DANS le conteneur et une copie de travail. Un serveur qui
        // crée des correctifs sans pouvoir les livrer est à moitié utile, et rien d'autre ne le
        // signale — c'est le champ qui l'aurait dit tout de suite (constat du 19/07/2026).
        // « Qui le serveur croit-il que je suis ? » — la question qu'un 403 ne répond pas.
        //
        // Le 03/08/2026, une identité correctement rattachée dans la console recevait quand même
        // « Caller is not attached to any environment ». La console lisait la ligne et l'affichait ;
        // le serveur, lui, ne la trouvait pas. Impossible de trancher de l'extérieur entre « la
        // ligne n'existe pas » et « on ne cherche pas avec la bonne valeur » — d'où cet endpoint.
        //
        // Il ne révèle QUE l'identité de l'appelant, telle que le serveur l'a lue. Rien sur les
        // autres, rien sur le contenu du tenant : un appelant anonyme n'apprend donc rien qu'il ne
        // sache déjà.
        app.MapGet("/whoami", async (HttpContext http, IdentityTenantMap identities) =>
        {
            var user = http.User;
            var authentifie = user?.Identity?.IsAuthenticated == true;
            // MÊME lecture que l'estampillage de production (#64). Un diagnostic qui lit autrement
            // que le code qu'il diagnostique ment : c'est ce qu'il a fait pendant un déploiement,
            // en annonçant « oid: null » alors que l'habilitation fonctionnait déjà.
            var oid = user is null ? null : ReadCallerIdentityForTests(user);
            var appId = user?.FindFirst("appid")?.Value ?? user?.FindFirst("azp")?.Value;

            return Results.Ok(new
            {
                authenticated = authentifie,
                oid,
                appId,
                userName = user?.FindFirst("preferred_username")?.Value ?? user?.FindFirst("name")?.Value,
                tenantId = user is null ? null : ReadTenantClaimForTests(user),
                // Ce que la recherche de rattachement rend RÉELLEMENT pour cette identité.
                mappedByOid = oid is null ? null : await identities.ResolveTenantAsync(oid),
                mappedByAppId = appId is null ? null : await identities.ResolveTenantAsync(appId),
                // Les types de revendications présents, sans leurs valeurs : si « oid » n'y est pas,
                // c'est que la bibliothèque l'a renommé, et la recherche cherchait un nom absent.
                claimTypes = user?.Claims.Select(c => c.Type).Distinct().OrderBy(t => t).ToArray() ?? [],
            });
        });

        app.MapGet("/healthz", (SnapshotOptions snapshots, AdoOptions ado) => Results.Ok(new
        {
            status = "ok",
            service = "D365ConsultantAgent.Mcp",
            delivery = DescribeDelivery(snapshots, ado),
        }));

        return app;
    }

    public static async Task RunStdioAsync(string[] args)
    {
        var builder = Host.CreateApplicationBuilder(args);
        builder.Services.AddSerilog();
        AddToolTelemetry(builder.Services, builder.Configuration);

        // ADR-016 — deux façons d'obtenir la gouvernance, et une seule est faite pour un poste.
        // **Mode mince** (`D365ConsultantAgent:Runner:GovernanceUrl` renseignée) : le runner appelle le serveur
        // hébergé et n'a besoin ni de chaîne PostgreSQL, ni de coffre, ni d'être joignable depuis
        // Azure. C'est ce qui permet de garder la base de contrôle fermée — elle ne porte qu'une
        // règle `AllowAzureServices`, et l'ouvrir par IP a été écarté (les adresses changent).
        // **Mode direct** : inchangé, pour le développement de D365ConsultantAgent lui-même.
        var runner = RunnerGovernanceOptions.FromConfiguration(builder.Configuration);
        var tenant = builder.Configuration["D365ConsultantAgent:DefaultTenant"] ?? "local";
        TenantSchemaName.Validate(tenant);

        builder.Services.AddSingleton<ITenantContext>(new StaticTenantContext(tenant));
        AddArtifactStore(builder.Services, builder.Configuration);

        if (!runner.Enabled)
        {
            builder.Services.AddControlPlane(ReadConfiguration(builder.Configuration));
            // F-605 : résolveur de secrets **cadré par l'ESN du tenant courant** (scoped). Il lit dans
            // le coffre de l'ESN quand elle en a un, sinon la config d'hôte (repli) — zéro régression
            // pour un tenant sans ESN/coffre. Le tenant vient du contexte de requête, jamais de
            // l'appelant. En mode mince il n'a pas lieu d'être : aucun secret client ne descend sur le
            // poste, c'est précisément ce que la bascule achète.
            builder.Services.AddScoped<ISecretResolver>(sp => new EsnScopedSecretResolver(
                sp.GetRequiredService<ITenantContext>(),
                sp.GetRequiredService<EsnRegistry>(),
                InstanceSecretResolver.Wrap(builder.Configuration, new ConfigurationSecretResolver(builder.Configuration))));
            builder.Services.AddDataverseGateway(builder.Configuration);
        }

        AddSnapshots(builder.Services, builder.Configuration);

        // ⚠️ APRÈS AddSnapshots, et c'est le point : celui-ci réenregistre `ISourceRepoProvider` et
        // `IWorkTracker` en *scoped*, résolus depuis la connexion du tenant. En injection de
        // dépendances, la DERNIÈRE inscription gagne — placées avant, les versions HTTP étaient
        // silencieusement écrasées, et le poste croyait qu'aucun dépôt n'était déclaré alors que le
        // serveur en rendait un. Constaté en jouant T5 le 03/08/2026.
        if (runner.Enabled)
        {
            builder.Services.AddSingleton(runner);
            builder.Services.AddSingleton<RunnerTokenProvider>();
            builder.Services.AddHttpClient<RunnerGovernanceClient>();
            builder.Services.AddSingleton<IRunLifecycleService, HttpRunLifecycleService>();
            builder.Services.AddSingleton<IActionLogStore, HttpActionLogStore>();
            builder.Services.AddSingleton<IUsageRecorder, HttpUsageRecorder>();
            builder.Services.AddSingleton<ISourceRepoProvider, HttpSourceRepoProvider>();
            // Le dépôt de livraison suit le même chemin que les sources : c'est le serveur qui le
            // nomme. Le poste ne doit pas le composer depuis sa propre configuration — ce serait
            // la connexion d'un client en désignant un autre.
            builder.Services.AddSingleton<IDeliveryRepoProvider, HttpDeliveryRepoProvider>();
            // La gate d'écriture (I2) tient sur le poste comme ailleurs : c'est le SERVEUR qui
            // tranche, le runner ne fait que demander. Sans cette ligne, tout tool d'écriture du
            // poste était refusé — trouvé en jouant T5 le 03/08/2026.
            builder.Services.AddSingleton<IApprovalService, HttpApprovalService>();
            // Les artefacts aussi : le poste ne touche jamais le compte de stockage, sinon il
            // faudrait lui accorder un acces donnees — une seconde porte, pour chaque consultant.
            builder.Services.AddSingleton<IArtifactStore, HttpArtifactStore>();
        }

        var mcp = builder.Services
            .AddMcpServer(options => options.ServerInfo = ServerImplementation)
            .WithStdioServerTransport();

        if (runner.Enabled)
        {
            // Le runner mince n'annonce que ce qu'il sait faire : compiler, tester, committer, plus
            // la sonde de capacités. Tout le reste — écritures Dataverse, gouvernance, livraison —
            // passe par le connecteur hébergé. Annoncer des tools qui tomberaient à l'appel serait
            // pire que ne pas les avoir : le consultant ne le découvrirait qu'au milieu d'un ticket.
            // `SnapshotTools` en fait partie : le dépaquetage exige `pac` et un disque, que le
            // serveur hébergé n'a pas (mesuré par get_server_info le 03/08/2026). Le serveur
            // exporte, le poste dépaquette et commite — même passage de relais que pour l'assembly.
            mcp.WithTools<Tools.PluginBuildTools>()
                .WithTools<Tools.ServerInfoTools>()
                .WithTools<Tools.SolutionUnpackTools>();
        }
        else
        {
            mcp.WithToolsFromAssembly(serializerOptions: ToolSerializerOptions);
        }

        mcp.WithRequestFilters(filters =>
        {
            filters.AddCallToolFilter(Protocol.EnvironmentStampFilter.CreateFilter());
            filters.AddCallToolFilter(ToolTelemetryFilter.CreateFilter());
            filters.AddCallToolFilter(WriteToolGate.CreateFilter(ReadWriteToolNames(builder.Configuration)));

            // Même exigence qu'en HTTP : le poste consultant parle aux mêmes clients stricts.
            filters.AddListToolsFilter(Protocol.ExplicitResultTypeFilter.CreateListFilter());
        });

        await builder.Build().RunAsync();
    }

    /// <summary>
    /// État de la chaîne de livraison sur cet hôte. Deux chemins possibles :
    /// **rest** (serveur hébergé — rapport et PR poussés par l'API Azure DevOps, aucun binaire
    /// externe, aucun état sur disque) et **git** (poste consultant, avec copie de travail, seul
    /// chemin capable de produire les snapshots XML puisqu'ils exigent `pac`).
    /// Diagnostic, jamais une décision d'autorisation.
    /// </summary>
    private static string DescribeDelivery(SnapshotOptions snapshots, AdoOptions ado)
    {
        if (!string.IsNullOrWhiteSpace(snapshots.RepoPath))
        {
            return Directory.Exists(Path.Combine(snapshots.RepoPath, ".git"))
                ? "git (working copy)"
                : "repo-missing";
        }

        return ado.IsConfigured ? "rest (Azure DevOps API)" : "disabled (no Ado section)";
    }

    private static IReadOnlySet<string> ReadWriteToolNames(IConfiguration configuration)
    {
        var names = new HashSet<string>(WriteToolGate.BuiltInWriteToolNames, StringComparer.Ordinal);
        names.UnionWith(configuration.GetSection("D365ConsultantAgent:WriteTools").Get<string[]>() ?? []);
        return names;
    }

    /// <summary>
    /// Câble la télémétrie des appels de tools (F-901). Le puits par défaut ne fait rien (aucune
    /// ressource requise en dev) ; dès qu'une chaîne Application Insights est configurée, on émet
    /// vers **le câblage existant** — aucune ressource payante nouvelle — avec un échantillonnage
    /// du trafic nominal **configurable** (<c>D365ConsultantAgent:Telemetry:SuccessSamplingPercentage</c>,
    /// défaut 100 ; refus et échecs toujours conservés).
    /// </summary>
    private static void AddToolTelemetry(IServiceCollection services, IConfiguration configuration)
    {
        // ⚠️ DEUX clés, et c'est la cause d'un silence total en production (constaté le 28/07).
        // App Service pose le réglage sous le nom `APPLICATIONINSIGHTS_CONNECTION_STRING` : c'est
        // une clé **plate**, que la configuration .NET ne traduit pas en `ApplicationInsights:
        // ConnectionString` (seul `__` devient `:`). On ne testait que la forme hiérarchique, donc
        // la condition était fausse sur l'instance déployée, `NullToolTelemetrySink` était retenu,
        // et F-901 n'a jamais émis un seul événement — vérifié : `AppEvents` vide sur 30 jours alors
        // qu'un ticket complet avait été déroulé.
        var connectionString = configuration["ApplicationInsights:ConnectionString"]
            ?? configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"];

        if (!string.IsNullOrWhiteSpace(connectionString))
        {
            services.AddApplicationInsightsTelemetry();
            var sampling = double.TryParse(
                configuration["D365ConsultantAgent:Telemetry:SuccessSamplingPercentage"],
                System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var pct)
                ? pct
                : 100;
            services.AddSingleton<IToolTelemetrySink>(sp =>
                new ApplicationInsightsToolTelemetrySink(sp.GetRequiredService<TelemetryClient>(), sampling));
        }

        services.TryAddSingleton<IToolTelemetrySink, NullToolTelemetrySink>();
    }

    /// <summary>
    /// Options de sérialisation des arguments d'outils.
    ///
    /// <para>Elles portent une seule tolérance : un tableau d'objets peut arriver <b>tel quel</b> ou
    /// <b>dans une chaîne</b>. Les clients MCP ne s'accordent pas sur ce point, et un client dont la
    /// liste d'outils date d'avant l'ajout d'un paramètre passe forcément par la seconde forme,
    /// faute de schéma pour la première. Constaté le 03/08/2026 en enregistrant le premier step à
    /// image : serveur à jour, schéma client en cache, appel refusé.</para>
    ///
    /// <para>Un outil ne doit pas dépendre de la façon dont son appelant emballe ses arguments. La
    /// tolérance s'arrête à l'emballage : le contenu est validé normalement.</para>
    /// </summary>
    private static readonly System.Text.Json.JsonSerializerOptions ToolSerializerOptions = CreerOptionsOutils();

    private static System.Text.Json.JsonSerializerOptions CreerOptionsOutils()
    {
        // ⚠️ On part des options DU SDK, jamais de `JsonSerializerOptions.Default`.
        //
        // Erreur commise puis mesurée le 03/08/2026 : partir des options par défaut de .NET fait
        // perdre la convention de nommage du protocole, et TOUTES les réponses d'outils passent en
        // PascalCase. 24 tests d'intégration sont tombés d'un coup — le genre de régression qui ne
        // se voit pas sur le tool qu'on modifiait, mais sur tous les autres.
        var options = new System.Text.Json.JsonSerializerOptions(ModelContextProtocol.McpJsonUtilities.DefaultOptions);
        options.Converters.Add(new Tools.JsonOrStringArrayConverter<Tools.StepImageArg>());
        return options;
    }

    private static void AddSnapshots(IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(SnapshotOptions.SectionName).Get<SnapshotOptions>() ?? new SnapshotOptions();
        services.AddSingleton(options);
        services.AddSingleton<ISolutionUnpacker, PacSolutionUnpacker>();
        services.AddSingleton<IGitSnapshotWriter, GitCliSnapshotWriter>();
        // Inscription explicite plutôt que par type : deux dépendances sont **facultatives**, et un
        // paramètre nullable ne suffit pas à le dire à l'injection de dépendances — elle les exige
        // quand même. Sur un poste consultant, `IRunRepository` (base de contrôle, fermée — #61) et
        // `IDataverseGateway` (aucun secret client) sont absents ; le service y sert uniquement à
        // dépaqueter un artefact déjà exporté par le serveur.
        services.AddScoped<ISolutionSnapshotService>(provider => new SolutionSnapshotService(
            provider.GetRequiredService<IRunLifecycleService>(),
            provider.GetService<IRunRepository>(),
            provider.GetService<IDataverseGateway>(),
            provider.GetRequiredService<IArtifactStore>(),
            provider.GetRequiredService<IActionLogStore>(),
            provider.GetRequiredService<IUsageRecorder>(),
            provider.GetRequiredService<ISolutionUnpacker>(),
            provider.GetRequiredService<IGitSnapshotWriter>(),
            provider.GetRequiredService<ISnapshotWorkspace>(),
            // Enregistre par le plan de controle, absent du poste : l'horloge systeme y convient.
            provider.GetService<TimeProvider>() ?? TimeProvider.System));
        // Solution Checker via l'API Power Apps Checker (REST) : aucun binaire `pac`, donc
        // opérationnel sur l'instance hébergée comme en local (F-606 bis / proposition #19).
        services.AddSingleton(configuration.GetSection(CheckerOptions.SectionName).Get<CheckerOptions>() ?? new CheckerOptions());
        services.AddScoped<ISolutionCheckerService, CheckerApiSolutionChecker>();
        services.AddScoped<IKnowledgeStore, D365ConsultantAgent.Knowledge.KnowledgeStore>();
        services.AddScoped<IMetadataSnapshotService, D365ConsultantAgent.Knowledge.MetadataSnapshotService>();

        var codeIndexOptions = configuration.GetSection(CodeIndexOptions.SectionName).Get<CodeIndexOptions>() ?? new CodeIndexOptions();
        services.AddSingleton(codeIndexOptions);
        var esnOptions = configuration.GetSection(D365ConsultantAgent.Core.Domain.EsnProfileOptions.SectionName).Get<D365ConsultantAgent.Core.Domain.EsnProfileOptions>()
            ?? new D365ConsultantAgent.Core.Domain.EsnProfileOptions();
        services.AddSingleton(esnOptions);
        var pluginOptions = configuration.GetSection(PluginPipelineOptions.SectionName).Get<PluginPipelineOptions>()
            ?? new PluginPipelineOptions();
        // La copie de travail du consultant vit sous `D365ConsultantAgent:Runner:*`, avec les deux autres
        // réglages de poste : c'est là qu'il la cherchera, pas sous `D365ConsultantAgent:Plugins`.
        pluginOptions.WorkspacePath ??= configuration["D365ConsultantAgent:Runner:WorkspacePath"];
        services.AddSingleton(pluginOptions);
        services.AddScoped<IPluginPipeline, PluginPipeline>();
        services.AddScoped<IPluginDeployer, PluginDeployer>();
        var adoOptions = configuration.GetSection(AdoOptions.SectionName).Get<AdoOptions>() ?? new AdoOptions();
        services.AddSingleton(adoOptions);
        services.AddSingleton<HttpClient>();

        // F-701 (volet Azure DevOps) : la livraison doit viser le dépôt/PAT DU TENANT, pas ceux de
        // l'hôte. Comme pour le gateway Dataverse, on résout la connexion ADO depuis la
        // ConnectionsJson du tenant courant (repli sur la config d'instance) et le WorkTracker
        // devient *scoped*. Aucun cache nécessaire ni fuite croisée possible : GitWorkTracker pose
        // le PAT **par requête** (jamais sur l'HttpClient partagé) et n'ouvre aucune connexion
        // persistante — contrairement à ServiceClient côté Dataverse.
        services.AddScoped<IWorkTracker>(provider =>
        {
            var codeIndex = provider.GetRequiredService<CodeIndexOptions>();
            var instance = provider.GetRequiredService<AdoOptions>();
            var http = provider.GetRequiredService<HttpClient>();
            var source = provider.GetService<ICurrentTenantConnectionSource>();
            var secrets = provider.GetService<ISecretResolver>() ?? InstanceSecretResolver.Wrap(configuration, new ConfigurationSecretResolver(configuration));

            var ado = TenantAdoResolver.Resolve(source?.GetConnectionsJson(), instance, secrets);
            return new GitWorkTracker(codeIndex, ado, http);
        });

        // F-707 : les dépôts de code source à indexer sont ceux **du client**, lus dans sa connexion
        // ADO — même résolution *scoped* que le WorkTracker ci-dessus. Sans cela, `index_code_repos`
        // indexait les dépôts configurés sur le SERVEUR, identiques pour tous les clients.
        services.AddScoped<ISourceRepoProvider>(provider =>
        {
            var source = provider.GetService<ICurrentTenantConnectionSource>();
            var secrets = provider.GetService<ISecretResolver>() ?? InstanceSecretResolver.Wrap(configuration, new ConfigurationSecretResolver(configuration));
            return new TenantSourceRepoProvider(source?.GetConnectionsJson(), secrets);
        });

        // #68 — même chose pour le dépôt de LIVRAISON. La destination des snapshots restait
        // `D365ConsultantAgent:Snapshots:RepoPath`, un chemin d'hôte partagé : la FIX d'un client s'y serait
        // déposée dans le dépôt d'un autre, exactement comme F-707 côté sources.
        services.AddScoped<IDeliveryRepoProvider>(provider =>
        {
            var source = provider.GetService<ICurrentTenantConnectionSource>();
            var secrets = provider.GetService<ISecretResolver>() ?? InstanceSecretResolver.Wrap(configuration, new ConfigurationSecretResolver(configuration));
            return new TenantDeliveryRepoProvider(source?.GetConnectionsJson(), secrets);
        });

        services.AddScoped<ISnapshotWorkspace>(provider => new TenantSnapshotWorkspace(
            provider.GetRequiredService<IDeliveryRepoProvider>(),
            provider.GetRequiredService<IWorkTracker>(),
            provider.GetRequiredService<AdoOptions>(),
            provider.GetRequiredService<SnapshotOptions>()));

        // F-707 incrément 3 : la copie de travail du pipeline plugin suit le même chemin. Sans elle,
        // tous les clients écrivaient dans `D365ConsultantAgent:Plugins:RepoPath` — une branche de plugin d'un
        // client pouvait donc être créée, et livrée, dans le dépôt d'un autre.
        services.AddScoped<IPluginWorkspace>(provider => new TenantPluginWorkspace(
            provider.GetRequiredService<ISourceRepoProvider>(),
            provider.GetRequiredService<IWorkTracker>(),
            TenantAdoResolver.Resolve(
                provider.GetService<ICurrentTenantConnectionSource>()?.GetConnectionsJson(),
                provider.GetRequiredService<AdoOptions>(),
                provider.GetService<ISecretResolver>() ?? InstanceSecretResolver.Wrap(configuration, new ConfigurationSecretResolver(configuration))),
            provider.GetRequiredService<PluginPipelineOptions>(),
            // #83 : le dépôt de livraison sert à EXCLURE, pas à choisir — on ne commite pas des
            // sources de plugin là où atterrissent les PR de solutions.
            provider.GetService<IDeliveryRepoProvider>()));
        services.AddScoped<IDeliveryReportService, DeliveryReportService>();
        services.AddScoped<ICodeIndexService, D365ConsultantAgent.Knowledge.CodeIndexService>();
    }

    private static void AddArtifactStore(IServiceCollection services, IConfiguration configuration)
    {
        var provider = configuration["D365ConsultantAgent:Artifacts:Provider"] ?? "FileSystem";
        if (string.Equals(provider, "AzureBlob", StringComparison.OrdinalIgnoreCase))
        {
            // Azure: the managed identity is preferred (no key anywhere, I9); the connection
            // string path remains for Azurite in local development.
            var blobServiceUri = configuration["D365ConsultantAgent:Artifacts:BlobServiceUri"];
            if (!string.IsNullOrWhiteSpace(blobServiceUri))
            {
                services.AddAzureBlobArtifactStoreWithIdentity(new Uri(blobServiceUri));
                return;
            }

            var connectionString = configuration.GetConnectionString("Artifacts")
                ?? throw new InvalidOperationException(
                    "D365ConsultantAgent:Artifacts:Provider is 'AzureBlob' but neither D365ConsultantAgent:Artifacts:BlobServiceUri "
                    + "(managed identity) nor ConnectionStrings:Artifacts (Azurite in dev) is configured — see README.md.");
            services.AddAzureBlobArtifactStore(connectionString);
        }
        else
        {
            services.AddFileSystemArtifactStore(configuration["D365ConsultantAgent:Artifacts:Root"] ?? ".local-artifacts");
        }
    }

    /// <summary>
    /// Lit et valide la configuration d'authentification (I7). En mode Entra, l'URL du serveur et
    /// l'autorité sont exigées au démarrage : sans elles on ne peut ni valider l'audience d'un
    /// jeton, ni publier les métadonnées de ressource — mieux vaut refuser de démarrer que
    /// démarrer en croyant être protégé.
    /// </summary>
    public static McpAuthOptions ReadAuthOptions(IConfiguration configuration)
    {
        var raw = configuration["D365ConsultantAgent:Auth:Mode"] ?? nameof(McpAuthMode.DevAuth);
        if (!Enum.TryParse<McpAuthMode>(raw, ignoreCase: true, out var mode))
        {
            throw new NotSupportedException(
                $"D365ConsultantAgent:Auth:Mode '{raw}' is unknown. Supported: {string.Join(", ", Enum.GetNames<McpAuthMode>())}.");
        }

        var options = new McpAuthOptions
        {
            Mode = mode,
            ServerUrl = configuration["D365ConsultantAgent:Auth:ServerUrl"],
            Authority = configuration["D365ConsultantAgent:Auth:Authority"],
        };

        if (mode == McpAuthMode.DevAuth)
        {
            Log.Warning(
                "DevAuth is active — development only: requests are NOT authenticated and the tenant "
                + "comes from a caller-supplied header. Never expose this mode to a public network.");
            return options;
        }

        if (string.IsNullOrWhiteSpace(options.ServerUrl) || string.IsNullOrWhiteSpace(options.Authority))
        {
            throw new InvalidOperationException(
                "D365ConsultantAgent:Auth:Mode is 'Entra' but D365ConsultantAgent:Auth:ServerUrl and D365ConsultantAgent:Auth:Authority are "
                + "required: the first is the expected token audience (resource indicator), the second the "
                + "Entra authority that signs them. Refusing to start half-protected.");
        }

        return options;
    }

    /// <summary>
    /// Câble le serveur en **resource server** OAuth 2.1 (I7) : il valide des jetons Entra, il n'en
    /// émet jamais. Le schéma MCP porte le défi 401 — il ajoute l'en-tête <c>WWW-Authenticate</c>
    /// avec le pointeur <c>resource_metadata</c> et publie
    /// <c>/.well-known/oauth-protected-resource</c>, ce qui permet à un client (VS Code…) de
    /// découvrir seul où s'authentifier. La validation des jetons, elle, est déléguée à
    /// Microsoft.Identity.Web — on n'écrit pas de vérification maison.
    /// </summary>
    private static void AddAuthentication(IServiceCollection services, IConfiguration configuration, McpAuthOptions auth)
    {
        if (auth.Mode != McpAuthMode.Entra)
        {
            return;
        }

        var authentication = services.AddAuthentication(options =>
        {
            options.DefaultChallengeScheme = McpAuthenticationDefaults.AuthenticationScheme;
            options.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
        });

        authentication.AddMicrosoftIdentityWebApi(
            jwtOptions =>
            {
                jwtOptions.Authority = auth.Authority;
                // L'audience doit désigner CE serveur : un jeton émis pour une autre API ne doit
                // jamais être accepté ici (rejeu de jeton — « token passthrough »).
                // Entra place dans `aud` le **client id** de la ressource (jetons v2) ou
                // `api://<client id>` (v1) — et non l'URL du serveur, qu'il ne connaît pas
                // (vérifié sur un vrai jeton le 19/07/2026 : un premier jeu d'audiences limité à
                // l'URL rejetait des jetons parfaitement valides). L'URL reste l'identifiant de
                // ressource annoncé dans les métadonnées, qui sert à la découverte par le client.
                jwtOptions.TokenValidationParameters.ValidAudiences =
                    BuildValidAudiences(configuration["AzureAd:ClientId"], auth.ServerUrl!);
            },
            identityOptions => configuration.GetSection("AzureAd").Bind(identityOptions));

        // Deux exigences de la spécification MCP côté client (documentation Claude, 19/07/2026) :
        //   1. `resource` doit correspondre **exactement** à l'URL saisie par l'utilisateur,
        //      terminaison `/mcp` comprise — sinon le client ne reconnaît pas la ressource ;
        //   2. Entra n'accepte pas un scope court : il lui faut la forme qualifiée
        //      `api://<client id>/<scope>`, sinon le jeton est refusé.
        // C'est ce qui est annoncé dans les métadonnées, donc ce que le client demandera.
        authentication.AddMcp(options => options.ResourceMetadata = new()
        {
            Resource = auth.ServerUrl!,
            AuthorizationServers = { auth.Authority! },
            ScopesSupported = [$"api://{configuration["AzureAd:ClientId"]}/{McpAuthOptions.ToolsScope}"],
        });

        // Autorisation (F-1008) : **un rôle connu OU une habilitation validée sur le chemin**.
        //
        // Une URL de connecteur `/mcp/{esn}/{env}` a déjà passé le contrôle d'habilitation du
        // middleware (rattachement identité→environnement, géré dans la console) — un contrôle
        // **plus précis** qu'un rôle d'annuaire, puisqu'il nomme l'environnement. Exiger en plus un
        // rôle obligeait à inscrire chaque consultant à **deux endroits** (console *et* portail
        // Entra) sans rien gagner : un rôle sans rattachement n'ouvre aucun environnement, et un
        // rattachement est déjà une décision d'administrateur.
        //
        // Le flux historique `/mcp` (sans chemin) **garde l'exigence de rôle** : lui n'a pas
        // d'habilitation par environnement et retombe sur le tenant par défaut — la relâcher y
        // serait une régression.
        services.AddAuthorization(options => options.AddPolicy(
            McpAuthOptions.McpAccessPolicy,
            policy => policy.RequireAuthenticatedUser().RequireAssertion(context =>
                McpAuthOptions.KnownRoles.Any(context.User.IsInRole)
                || (context.Resource as HttpContext)?.Items.ContainsKey(McpAuthOptions.EntitledItemKey) == true)));

        Log.Information(
            "Entra authentication is active — resource {Resource}, authority {Authority}",
            auth.ServerUrl,
            auth.Authority);
    }

    /// <summary>
    /// Audiences acceptées pour un jeton (I7). Entra place dans <c>aud</c> le **client id** de la
    /// ressource (jetons v2) ou <c>api://&lt;client id&gt;</c> (v1) — jamais l'URL du serveur,
    /// qu'il ne connaît pas. Une première version n'acceptait que l'URL et rejetait des jetons
    /// parfaitement valides (constaté sur un vrai jeton le 19/07/2026). L'URL reste acceptée car
    /// c'est l'identifiant de ressource annoncé dans les métadonnées.
    /// Ne jamais élargir cette liste à une audience générique : c'est elle qui empêche qu'un jeton
    /// émis pour une AUTRE API soit rejoué ici.
    /// </summary>
    public static string[] BuildValidAudiences(string? clientId, string serverUrl)
    {
        var audiences = new List<string> { serverUrl, serverUrl.TrimEnd('/') };
        if (!string.IsNullOrWhiteSpace(clientId))
        {
            audiences.Add(clientId);
            audiences.Add($"api://{clientId}");
        }

        return [.. audiences.Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    /// <summary>
    /// Lit la chaîne de la base de contrôle, ou explique quoi faire.
    ///
    /// <para>L'ancien message proposait les <b>user-secrets</b> en premier et renvoyait au README.
    /// Les deux étaient des impasses pour un consultant (#60, constaté le 30/07) : un binaire publié
    /// ne lit pas les user-secrets — ils sont liés au projet en développement — et le README ne
    /// nommait aucune clé. Le message nomme donc désormais les variables, leur forme, et d'où vient
    /// la valeur.</para>
    /// </summary>
    private static string ReadConfiguration(IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("ControlPlane");

        // Vide, pas seulement absent : l'appsettings livré porte un emplacement à remplir, et une
        // valeur laissée vide doit donner CE message plutôt qu'une erreur de pilote incompréhensible.
        return !string.IsNullOrWhiteSpace(connectionString)
            ? connectionString
            : throw new InvalidOperationException(
                "The control plane is not configured (ConnectionStrings:ControlPlane). "
                + "Set the following environment variables — in an environment, ':' is written '__': "
                + "ConnectionStrings__ControlPlane, Dataverse__Url, Dataverse__TenantId, Dataverse__ClientId, "
                + "Dataverse__ClientSecret, Dataverse__AuthMode, D365ConsultantAgent__DefaultTenant. "
                + "These values come from your service provider's administrator: the connection string "
                + "points at the provider's control plane, where your client was onboarded — not a local "
                + "database. User-secrets do NOT work here: they are tied to the project in development "
                + "and never read by a published binary. Details: docs/GETTING_STARTED.md.");
    }

    /// <summary>Exposé pour les tests : la règle mérite d'être éprouvée cas par cas (#64).</summary>
    public static string? ReadCallerIdentityForTests(System.Security.Claims.ClaimsPrincipal user) =>
        Revendication(user, ClaimConstants.Oid, ClaimConstants.ObjectId);

    /// <summary>Exposé pour les tests (#64).</summary>
    public static string? ReadTenantClaimForTests(System.Security.Claims.ClaimsPrincipal user) =>
        Revendication(user, ClaimConstants.Tid, ClaimConstants.TenantId);

    /// <summary>
    /// Lit une revendication sous son nom court <b>ou</b> sous l'URI que la bibliothèque JWT lui
    /// substitue. Les deux formes existent selon la configuration de mappage ; en lire une seule,
    /// c'est dépendre d'un réglage qu'on ne contrôle pas toujours.
    /// </summary>
    private static string? Revendication(System.Security.Claims.ClaimsPrincipal user, string nomCourt, string uri) =>
        user.FindFirst(nomCourt)?.Value ?? user.FindFirst(uri)?.Value;
}
