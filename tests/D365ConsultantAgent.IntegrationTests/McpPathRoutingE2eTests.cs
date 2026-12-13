using System.Net;
using System.Net.Http.Json;
using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Mcp;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-1003/F-805 : le routage `/mcp/{esnId}/{envCode}` **à travers le vrai pipeline HTTP** — pas le
/// middleware isolé. C'est CE test qui aurait attrapé le bug trouvé en live le 22/07/2026 : la
/// réécriture de chemin arrivait APRÈS la sélection d'endpoint (UseRouting auto-inséré en tête),
/// et un chemin valide finissait en 404 vide sans jamais atteindre le handler MCP.
/// </summary>
[Collection("postgres")]
public class McpPathRoutingE2eTests : IAsyncLifetime
{
    /// <summary>Estampille l'appelant depuis un en-tête de test — tout en amont du pipeline.</summary>
    private sealed class TestCallerFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, nextMiddleware) =>
            {
                if (context.Request.Headers.TryGetValue("X-Test-AppId", out var appId))
                {
                    context.RequestServices.GetRequiredService<RequestCallerContext>().AppId = appId.ToString();
                }

                await nextMiddleware();
            });
            next(app);
        };
    }

    private readonly PostgresContainerFixture _fixture;
    private WebApplication? _app;
    private string _baseUrl = string.Empty;
    private int _esnShortId;
    private string _schema = string.Empty;

    public McpPathRoutingE2eTests(PostgresContainerFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        _schema = $"pe{suffix}";
        var esns = new EsnRegistry(_fixture.ConnectionString);
        var esn = await esns.UpsertAsync($"esn{suffix}");
        _esnShortId = esn.ShortId;
        await new TenantRegistry(_fixture.ConnectionString).RegisterAsync(_schema, "Path E2E");
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(_schema);
        await esns.AttachTenantAsync(_schema, esn.Id);
        await esns.SetEnvMetadataAsync(_schema, "prod", null);
        // Habilitation : le connecteur (appId) est rattaché à cet env.
        await new IdentityTenantMap(_fixture.ConnectionString).MapAsync($"app-{suffix}", _schema);

        _app = McpAppFactory.BuildHttpApp(
            [],
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
                ["D365ConsultantAgent:Artifacts:Root"] = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N")),
            },
            services => services.AddSingleton<IStartupFilter, TestCallerFilter>());
        _app.Urls.Add("http://127.0.0.1:0");
        await _app.StartAsync();
        _baseUrl = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    private HttpClient Client(string? appId = null)
    {
        var client = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        client.DefaultRequestHeaders.Add("Accept", "application/json, text/event-stream");
        if (appId is not null)
        {
            client.DefaultRequestHeaders.Add("X-Test-AppId", appId);
        }

        return client;
    }

    private static object Initialize() => new
    {
        jsonrpc = "2.0",
        id = 1,
        method = "initialize",
        @params = new { protocolVersion = "2024-11-05", capabilities = new { }, clientInfo = new { name = "e2e", version = "1.0" } },
    };

    [Fact]
    public async Task An_entitled_connector_reaches_the_mcp_handler_through_the_path()
    {
        var suffix = _schema[2..];
        using var client = Client(appId: $"app-{suffix}");

        using var response = await client.PostAsJsonAsync($"/mcp/{_esnShortId}/prod", Initialize());

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "la réécriture doit re-router vers le handler MCP — c'est le bug live du 22/07");
        (await response.Content.ReadAsStringAsync()).Should().Contain("d365agent",
            "la réponse initialize porte le serverInfo du serveur D365ConsultantAgent");
    }

    [Fact]
    public async Task An_unmapped_caller_gets_403_and_an_unknown_env_404_through_the_real_pipeline()
    {
        using var stranger = Client(appId: $"app-stranger-{Guid.NewGuid():N}");
        using var forbidden = await stranger.PostAsJsonAsync($"/mcp/{_esnShortId}/prod", Initialize());
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await forbidden.Content.ReadAsStringAsync()).Should().Contain("not entitled");

        using var unknown = await stranger.PostAsJsonAsync($"/mcp/{_esnShortId}/nope", Initialize());
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await unknown.Content.ReadAsStringAsync()).Should().Contain("not_found");
    }

    [Fact]
    public async Task An_entitled_caller_needs_no_directory_role()
    {
        // F-1008 — le cœur de la simplification : ajouter un consultant doit se faire d'UN SEUL
        // endroit (la console). Ici l'appelant n'a **aucun rôle d'annuaire** ; seule son
        // autorisation sur l'environnement le laisse entrer. Le pipeline tourne en DevAuth, donc
        // ce test vérifie le chemin d'habilitation ; la politique de rôle elle-même est couverte
        // par McpEntraAuthTests.
        var suffix = _schema[2..];
        using var client = Client(appId: $"app-{suffix}");

        using var response = await client.PostAsJsonAsync($"/mcp/{_esnShortId}/prod", Initialize());

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "l'autorisation accordée dans la console suffit — aucun aller-retour par le portail Entra");
    }

    [Fact]
    public async Task The_plain_mcp_flow_is_untouched()
    {
        using var client = Client();
        client.DefaultRequestHeaders.Add(D365ConsultantAgent.Mcp.Tenancy.TenantResolutionMiddleware.TenantHeaderName, _schema);

        using var response = await client.PostAsJsonAsync("/mcp", Initialize());

        response.StatusCode.Should().Be(HttpStatusCode.OK, "le flux /mcp historique reste inchangé");
    }
}
