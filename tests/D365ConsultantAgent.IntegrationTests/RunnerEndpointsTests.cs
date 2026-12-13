using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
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
/// ADR-016 — la gouvernance servie au runner consultant, éprouvée **à travers le vrai pipeline
/// HTTP**, pas le middleware isolé.
///
/// <para>Ce que ces tests figent tient en deux propriétés. D'abord que <c>/runner/{esn}/{env}/…</c>
/// hérite <b>exactement</b> de l'habilitation du connecteur MCP : un poste non rattaché doit être
/// refusé là comme ailleurs, sinon on aurait ouvert une seconde porte en croyant réutiliser la
/// première. Ensuite qu'un acteur envoyé par le poste <b>ne survit pas</b> : le journal I5 ne vaut
/// que si sa signature vient du jeton, jamais du corps de la requête.</para>
/// </summary>
[Collection("postgres")]
public class RunnerEndpointsTests : IAsyncLifetime
{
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
    private string _suffix = string.Empty;

    public RunnerEndpointsTests(PostgresContainerFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        _suffix = Guid.NewGuid().ToString("N")[..8];
        var schema = $"rn{_suffix}";
        var esns = new EsnRegistry(_fixture.ConnectionString);
        var esn = await esns.UpsertAsync($"esn{_suffix}");
        _esnShortId = esn.ShortId;
        await new TenantRegistry(_fixture.ConnectionString).RegisterAsync(schema, "Runner endpoints");
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(schema);
        await esns.AttachTenantAsync(schema, esn.Id);
        await esns.SetEnvMetadataAsync(schema, "dev", null);
        await new IdentityTenantMap(_fixture.ConnectionString).MapAsync($"app-{_suffix}", schema);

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

    private HttpClient Client(string? appId)
    {
        var client = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        if (appId is not null)
        {
            client.DefaultRequestHeaders.Add("X-Test-AppId", appId);
        }

        return client;
    }

    private string Root => $"/runner/{_esnShortId}/dev";

    [Fact]
    public async Task An_entitled_runner_opens_a_run_reads_it_back_and_journals_against_it()
    {
        using var client = Client($"app-{_suffix}");

        using var opened = await client.PostAsJsonAsync($"{Root}/runs",
            new { workItemId = "4242", type = "Bug", summary = "T5 — plugin depuis le poste" });
        opened.StatusCode.Should().Be(HttpStatusCode.OK);

        var run = JsonDocument.Parse(await opened.Content.ReadAsStringAsync()).RootElement;
        var runId = run.GetProperty("id").GetGuid();
        run.GetProperty("workItemId").GetString().Should().Be("4242");

        using var reread = await client.GetAsync($"{Root}/runs/{runId}");
        reread.StatusCode.Should().Be(HttpStatusCode.OK);

        using var journaled = await client.PostAsJsonAsync($"{Root}/journal", new
        {
            runId,
            workItemId = "4242",
            toolName = "build_plugin",
            outcome = "Success",
            payloadJson = """{"project":"Contoso.Plugins"}""",
        });
        journaled.StatusCode.Should().Be(HttpStatusCode.OK);

        using var entries = await client.GetAsync($"{Root}/journal/{runId}");
        (await entries.Content.ReadAsStringAsync()).Should().Contain("build_plugin",
            "une action faite sur le poste doit apparaitre dans le journal du serveur (I5)");
    }

    [Fact]
    public async Task An_actor_claimed_by_the_machine_does_not_survive()
    {
        // Le store estampille depuis l'identite ambiante et ne remplace pas un acteur deja porte
        // par l'entree. Sans effacement cote endpoint, un poste signerait donc ses actions du nom
        // de son choix, et l'audit I5 ne vaudrait plus rien.
        using var client = Client($"app-{_suffix}");

        using var opened = await client.PostAsJsonAsync($"{Root}/runs",
            new { workItemId = "4243", type = "Bug", summary = "usurpation" });
        var runId = JsonDocument.Parse(await opened.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        await client.PostAsJsonAsync($"{Root}/journal", new
        {
            runId,
            workItemId = "4243",
            toolName = "commit_files",
            outcome = "Success",
            actor = "directeur.technique@client.example",
        });

        using var entries = await client.GetAsync($"{Root}/journal/{runId}");
        var texte = await entries.Content.ReadAsStringAsync();

        texte.Should().Contain("commit_files", "l'entree est bien enregistree");
        texte.Should().NotContain("directeur.technique@client.example",
            "l'acteur vient du jeton, jamais du corps de la requete");
    }

    [Fact]
    public async Task The_runner_path_inherits_the_entitlement_of_the_mcp_connector()
    {
        using var stranger = Client($"app-stranger-{Guid.NewGuid():N}");

        using var forbidden = await stranger.GetAsync($"{Root}/source-repos");
        forbidden.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "un poste non rattache n'a pas plus de droits ici que sur le connecteur MCP");

        using var unknown = await stranger.GetAsync($"/runner/{_esnShortId}/nexistepas/source-repos");
        unknown.StatusCode.Should().Be(HttpStatusCode.NotFound,
            "un env inconnu ne revele pas son existence");
    }

    [Fact]
    public async Task Usage_recorded_from_the_machine_is_accepted()
    {
        using var client = Client($"app-{_suffix}");

        using var response = await client.PostAsJsonAsync($"{Root}/usage", new
        {
            kind = nameof(UsageKind.JobMinutes),
            quantity = 3m,
            unit = "minute",
            workItemId = "4242",
            metadataJson = """{"tool":"build_plugin"}""",
        });

        response.StatusCode.Should().Be(HttpStatusCode.Accepted);
    }

    [Fact]
    public async Task Source_repos_carry_a_clone_url_so_the_machine_needs_no_connection_details()
    {
        // ADR-016 : le poste n'a ni organisation, ni projet, ni secret. Sans URL toute faite, le
        // pipeline plugin s'arrete au premier appel — constate le 30/07 en preparant T5.
        using var client = Client($"app-{_suffix}");

        using var response = await client.GetAsync($"{Root}/source-repos");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        // Aucun depot n'est declare sur ce tenant de test : le tableau est vide, et c'est deja une
        // information — l'endpoint repond, l'habilitation passe. Que l'URL soit UTILISEE par le
        // poste est verifie la ou cela se joue, dans TenantPluginWorkspaceTests.
        (await response.Content.ReadAsStringAsync()).Trim().Should().Be("[]");
    }

    [Fact]
    public async Task The_write_gate_is_arbitrated_by_the_server_not_by_the_machine()
    {
        // Trou trouve le 03/08/2026 en jouant T5 : le mode mince n'enregistrait pas
        // IApprovalService, donc TOUT tool d'ecriture du poste etait refuse. Quatre interfaces
        // avaient ete remotees, il en fallait cinq — et seul un vrai ticket plugin l'a revele.
        using var client = Client($"app-{_suffix}");

        using var opened = await client.PostAsJsonAsync($"{Root}/runs",
            new { workItemId = "4244", type = "Evolution", summary = "gate depuis le poste" });
        var runId = JsonDocument.Parse(await opened.Content.ReadAsStringAsync()).RootElement.GetProperty("id").GetGuid();

        using var refuse = await client.PostAsJsonAsync($"{Root}/approvals/verify", new
        {
            runId,
            planHash = "0000000000000000000000000000000000000000000000000000000000000000",
            toolName = "build_plugin",
        });

        refuse.StatusCode.Should().Be(HttpStatusCode.OK,
            "un refus est une REPONSE metier a relayer mot pour mot, pas une erreur de transport");

        var verdict = JsonDocument.Parse(await refuse.Content.ReadAsStringAsync()).RootElement;
        verdict.GetProperty("allowed").GetBoolean().Should().BeFalse("aucun plan n'est approuve sur ce run");
        verdict.GetProperty("reason").GetString().Should().NotBeNullOrWhiteSpace(
            "le poste doit pouvoir dire POURQUOI il est refuse");
    }
}
