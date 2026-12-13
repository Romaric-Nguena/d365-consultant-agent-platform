using System.Net;
using System.Text;
using D365ConsultantAgent.Mcp;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-602 (I7) : le serveur MCP en mode Entra est un **resource server** OAuth 2.1. Ces tests
/// prouvent la fermeture effective de la porte constatée ouverte le 19/07/2026 — un appel
/// anonyme n'obtient plus de session MCP — et la conformité à la spécification d'autorisation
/// MCP, qui seule permet à un client (VS Code…) de découvrir tout seul où s'authentifier.
/// </summary>
[Collection("postgres")]
public class McpEntraAuthTests : IAsyncLifetime
{
    private const string ServerUrl = "https://d365agent-mcp.example.net";
    private const string Authority = "https://login.microsoftonline.com/00000000-0000-0000-0000-000000000001/v2.0";

    private readonly PostgresContainerFixture _fixture;
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public McpEntraAuthTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    private int _esnShortId;

    public async Task InitializeAsync()
    {
        // Un env RÉEL : sans lui, une URL de connecteur est un 404 légitime (on ne révèle rien) —
        // c'est le cas « chemin valide, appelant anonyme » qui doit rendre le défi 401.
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var esns = new D365ConsultantAgent.ControlPlane.EsnRegistry(_fixture.ConnectionString);
        var esn = await esns.UpsertAsync($"esn{suffix}");
        _esnShortId = esn.ShortId;
        var schema = $"ea{suffix}";
        await new D365ConsultantAgent.ControlPlane.TenantRegistry(_fixture.ConnectionString).RegisterAsync(schema, "Entra auth");
        await new D365ConsultantAgent.ControlPlane.TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(schema);
        await esns.AttachTenantAsync(schema, esn.Id);
        await esns.SetEnvMetadataAsync(schema, "prod", null);

        _app = McpAppFactory.BuildHttpApp([], new Dictionary<string, string?>
        {
            ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
            ["D365ConsultantAgent:Auth:Mode"] = "Entra",
            ["D365ConsultantAgent:Auth:ServerUrl"] = ServerUrl,
            ["D365ConsultantAgent:Auth:Authority"] = Authority,
            ["AzureAd:ClientId"] = "00000000-0000-0000-0000-000000000002",
            ["AzureAd:TenantId"] = "00000000-0000-0000-0000-000000000001",
            ["AzureAd:Instance"] = "https://login.microsoftonline.com/",
        });
        _app.Urls.Add("http://127.0.0.1:0");
        await _app.StartAsync();
        _baseUrl = _app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    private static HttpRequestMessage InitializeRequest() => new(HttpMethod.Post, "/mcp")
    {
        Content = new StringContent(
            """{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2024-11-05","capabilities":{},"clientInfo":{"name":"probe","version":"0"}}}""",
            Encoding.UTF8,
            "application/json"),
    };

    [Fact]
    public async Task An_anonymous_call_no_longer_opens_a_session()
    {
        using var client = new HttpClient { BaseAddress = new Uri(_baseUrl) };

        var response = await client.SendAsync(InitializeRequest());

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "this exact call opened an MCP session before F-602");
        (await response.Content.ReadAsStringAsync()).Should().NotContain("serverInfo",
            "nothing about the server must leak to an unauthenticated caller");
    }

    [Fact]
    public async Task A_forged_token_is_rejected()
    {
        using var client = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        var request = InitializeRequest();
        request.Headers.Add("Authorization", "Bearer not-a-real-token");

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
    }

    [Fact]
    public async Task The_tenant_header_alone_no_longer_grants_anything()
    {
        using var client = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        var request = InitializeRequest();
        request.Headers.Add("X-D365ConsultantAgent-Tenant", "someone_elses_tenant");

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "choosing a tenant must never be enough to be served");
    }

    [Fact]
    public async Task The_challenge_tells_the_client_where_to_authenticate()
    {
        using var client = new HttpClient { BaseAddress = new Uri(_baseUrl) };

        var response = await client.SendAsync(InitializeRequest());

        var challenge = response.Headers.WwwAuthenticate.ToString();
        challenge.Should().Contain("Bearer");
        challenge.Should().Contain("resource_metadata",
            "without this pointer an MCP client cannot discover the authorization server (RFC 9728)");
    }

    [Fact]
    public async Task The_protected_resource_metadata_is_published()
    {
        using var client = new HttpClient { BaseAddress = new Uri(_baseUrl) };

        var response = await client.GetAsync("/.well-known/oauth-protected-resource");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var document = await response.Content.ReadAsStringAsync();
        document.Should().Contain(ServerUrl, "the resource identifier is the expected token audience");
        document.Should().Contain(Authority, "the client must learn which authorization server to use");
        document.Should().Contain("mcp:tools");
    }

    [Fact]
    public async Task A_connector_path_publishes_metadata_naming_that_connector()
    {
        // ⚠️ CE TEST A ÉTÉ RENVERSÉ le 11/08/2026, et le dire importe autant que le corriger.
        //
        // Sa version précédente exigeait l'inverse : que la métadonnée d'un chemin de connecteur
        // annonce l'URL **du serveur**, parce que seule celle-là est enregistrée en Application ID
        // URI chez Entra (vécu le 22/07, `AADSTS9010010`). Le raisonnement était juste sur son
        // objet — et il figeait un écart à la RFC 9728, qui exige que la ressource annoncée soit
        // celle qu'on a demandée.
        //
        // Ce que l'écart coûtait, mesuré le 10/08 en branchant Visual Studio : le client rejette le
        // document (« Request Uri '…/mcp' must match MCP server Uri '…/mcp/1000/client4' »), ne
        // retient aucun identifiant client, et l'authentification échoue **sans message utile**.
        // Un seul client avait été essayé, donc l'écart passait pour un compromis sans victime.
        //
        // La contrainte Entra n'est pas ignorée pour autant : elle est satisfaite par la **portée**,
        // qui reste celle qui est enregistrée. Chez Entra, c'est le `scope` qui porte l'audience du
        // jeton, pas l'identifiant de ressource.
        using var client = new HttpClient { BaseAddress = new Uri(_baseUrl) };

        var response = await client.GetAsync($"/.well-known/oauth-protected-resource/mcp/{_esnShortId}/prod");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var document = await response.Content.ReadAsStringAsync();
        document.Should().Contain($"{ServerUrl}/mcp/{_esnShortId}/prod",
            "RFC 9728 : la ressource annoncée est celle qu'on a demandée, sinon le client refuse le document");
        document.Should().Contain("mcp:tools",
            "la portée, elle, reste celle qu'Entra connaît — c'est elle qui porte l'audience du jeton");
        document.Should().Contain(Authority);
    }

    [Fact]
    public async Task The_challenge_of_a_connector_path_points_to_its_own_metadata()
    {
        using var client = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        var request = new HttpRequestMessage(HttpMethod.Post, $"/mcp/{_esnShortId}/prod")
        {
            Content = new StringContent("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{}}""", Encoding.UTF8, "application/json"),
        };

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "un appelant anonyme sur une URL de connecteur doit recevoir le DÉFI, pas un cul-de-sac");
        response.Headers.WwwAuthenticate.ToString().Should().Contain($"oauth-protected-resource/mcp/{_esnShortId}/prod",
            "le défi doit pointer la métadonnée DE CE connecteur");
    }

    [Fact]
    public async Task The_legacy_mcp_flow_still_demands_a_known_role()
    {
        // F-1008 : la souplesse ne vaut QUE pour les URLs de connecteur, qui portent une
        // habilitation par environnement. Le flux `/mcp` historique retombe sur le tenant par
        // défaut — y relâcher l'exigence de rôle serait une régression de sécurité.
        using var client = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        var request = InitializeRequest();
        request.Headers.Add("X-D365ConsultantAgent-Tenant", "whatever");

        var response = await client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "sans jeton valide porteur d'un rôle, le flux historique reste fermé");
    }

    [Fact]
    public async Task The_health_probe_stays_anonymous()
    {
        using var client = new HttpClient { BaseAddress = new Uri(_baseUrl) };

        var response = await client.GetAsync("/healthz");

        response.StatusCode.Should().Be(HttpStatusCode.OK,
            "the platform probes it without a token; it reveals nothing exploitable");
    }

    [Theory]
    [InlineData(null, Authority)]
    [InlineData(ServerUrl, null)]
    public void Entra_mode_refuses_to_start_half_configured(string? serverUrl, string? authority)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["D365ConsultantAgent:Auth:Mode"] = "Entra",
                ["D365ConsultantAgent:Auth:ServerUrl"] = serverUrl,
                ["D365ConsultantAgent:Auth:Authority"] = authority,
            })
            .Build();

        var act = () => McpAppFactory.ReadAuthOptions(configuration);

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Refusing to start half-protected*");
    }

    [Fact]
    public void An_unknown_auth_mode_is_refused_rather_than_silently_ignored()
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["D365ConsultantAgent:Auth:Mode"] = "None" })
            .Build();

        var act = () => McpAppFactory.ReadAuthOptions(configuration);

        act.Should().Throw<NotSupportedException>().WithMessage("*is unknown*");
    }
}
