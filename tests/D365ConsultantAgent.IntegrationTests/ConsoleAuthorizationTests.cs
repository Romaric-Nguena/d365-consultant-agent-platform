using System.Net;
using System.Text;
using System.Text.Json;
using D365ConsultantAgent.AdminApi;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-603 : jusqu'ici tout utilisateur authentifié sur la console était administrateur complet de
/// tous les tenants. Ces tests prouvent la frontière codée : **lire** est ouvert à tout rôle
/// connu, **changer l'état** est réservé aux administrateurs — un consultant ne doit pas pouvoir
/// suspendre le tenant d'un client en production.
/// </summary>
[Collection("postgres")]
public class ConsoleAuthorizationTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public ConsoleAuthorizationTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _app = AdminApiFactory.BuildApp([], new Dictionary<string, string?>
        {
            ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
            // Mode réel : c'est bien l'autorisation qu'on teste, pas le contournement de dev.
            ["D365ConsultantAgent:Console:AuthMode"] = "EasyAuth",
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

    /// <summary>Reproduit l'en-tête qu'Easy Auth injecte après avoir validé le jeton.</summary>
    private static string PrincipalHeader(params string[] roles)
    {
        var claims = roles.Select(r => new { typ = "roles", val = r })
            .Concat([new { typ = "name", val = "consultant@esn.example" }]);
        var payload = JsonSerializer.Serialize(new { auth_typ = "aad", claims });
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
    }

    private HttpClient Client(params string[] roles)
    {
        var client = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        if (roles.Length > 0)
        {
            client.DefaultRequestHeaders.Add(EasyAuthPrincipal.HeaderName, PrincipalHeader(roles));
        }

        return client;
    }

    [Fact]
    public async Task Without_a_principal_the_api_serves_nothing()
    {
        using var client = Client();

        var response = await client.GetAsync("/api/tenants");

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "if the platform protection is missing we refuse rather than serve in the clear");
    }

    [Fact]
    public async Task An_authenticated_user_without_any_role_gets_nothing()
    {
        using var client = Client("SomeUnrelatedRole");

        var response = await client.GetAsync("/api/tenants");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "being in the directory must not be enough — that was the hole before F-603");
    }

    [Theory]
    [InlineData(ConsoleRoles.EsnConsultant)]
    [InlineData(ConsoleRoles.EsnAdmin)]
    [InlineData(ConsoleRoles.D365ConsultantAgentAdmin)]
    public async Task Every_known_role_may_read(string role)
    {
        using var client = Client(role);

        var response = await client.GetAsync("/api/tenants");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task A_consultant_cannot_suspend_a_tenant()
    {
        using var client = Client(ConsoleRoles.EsnConsultant);

        var response = await client.PostAsync("/api/tenants/whatever/suspend", null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "suspending cuts every write tool for that client — read-only means read-only");
        (await response.Content.ReadAsStringAsync()).Should().Contain(ConsoleRoles.EsnAdmin,
            "the refusal must say which role is required");
    }

    [Fact]
    public async Task A_consultant_cannot_onboard_a_client()
    {
        using var client = Client(ConsoleRoles.EsnConsultant);

        var response = await client.PostAsync("/api/tenants",
            new StringContent("""{"schema":"x","displayName":"X"}""", Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task An_esn_admin_may_change_state()
    {
        using var client = Client(ConsoleRoles.EsnAdmin);

        var response = await client.PostAsync("/api/tenants/unknown_tenant/suspend", null);

        response.StatusCode.Should().NotBe(HttpStatusCode.Forbidden,
            "an ESN admin is allowed through; the tenant simply does not exist here");
    }

    [Fact]
    public async Task A_new_endpoint_is_protected_by_default()
    {
        using var client = Client(ConsoleRoles.EsnConsultant);

        // Chemin inexistant sous /api : la règle globale s'applique avant tout routage, donc une
        // écriture est refusée même sans endpoint — c'est la propriété recherchée.
        var response = await client.PostAsync("/api/some/future/endpoint", null);

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden,
            "protection must not depend on remembering an attribute on each new endpoint");
    }

    [Fact]
    public async Task Mapping_an_identity_requires_an_admin_role()
    {
        // F-701 : rattacher une identité à un tenant change qui écrit où — c'est une action
        // d'administration, jamais accessible à un simple consultant.
        using var client = Client(ConsoleRoles.EsnConsultant);

        var response = await client.PostAsync("/api/tenants/whatever/identities",
            new StringContent("{\"identityId\":\"oid-x\"}", Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task Selecting_a_publisher_requires_an_admin_role()
    {
        // F-703 : choisir l'éditeur d'un client fixe QUI écrit et sous quel préfixe — action
        // d'administration, jamais accessible à un simple consultant.
        using var client = Client(ConsoleRoles.EsnConsultant);

        var response = await client.PutAsync("/api/tenants/whatever/publishers/default",
            new StringContent("{\"uniqueName\":\"contoso\"}", Encoding.UTF8, "application/json"));

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [InlineData(ConsoleRoles.EsnConsultant, false, false)]
    [InlineData(ConsoleRoles.EsnAdmin, true, false)]
    [InlineData(ConsoleRoles.D365ConsultantAgentAdmin, true, true)]
    public async Task Me_derives_write_capability_and_editor_status_from_the_role(string role, bool canWrite, bool isEditor)
    {
        // F-802 : la console dérive sa visibilité du rôle. `canWrite` distingue le consultant
        // (lecture seule) des administrateurs ; `isEditor` distingue l'éditeur (traverse toutes
        // les ESN) d'un Esn.Admin (cadré à la sienne).
        using var client = Client(role);

        var response = await client.GetAsync("/api/me");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;
        root.GetProperty("role").GetString().Should().Be(role);
        root.GetProperty("canWrite").GetBoolean().Should().Be(canWrite);
        root.GetProperty("isEditor").GetBoolean().Should().Be(isEditor);
    }

    [Fact]
    public async Task Me_carries_the_signed_in_user_for_the_account_menu()
    {
        // Le menu compte lit l'identité **ici**, dans l'appel que la console fait déjà au
        // démarrage. L'alternative — appeler `/.auth/me` depuis le navigateur — coûte un second
        // aller-retour et oblige le front à parser le format de claims d'Easy Auth.
        var claims = new object[]
        {
            new { typ = "roles", val = ConsoleRoles.EsnAdmin },
            new { typ = "name", val = "Admin ESN" },
            new { typ = "preferred_username", val = "admin@esn.example" },
        };
        var header = Convert.ToBase64String(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(new { auth_typ = "aad", claims })));

        using var client = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        client.DefaultRequestHeaders.Add(EasyAuthPrincipal.HeaderName, header);

        var response = await client.GetAsync("/api/me");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("userName").GetString().Should().Be("Admin ESN");
        doc.RootElement.GetProperty("userEmail").GetString().Should().Be("admin@esn.example");
    }

    [Fact]
    public async Task Me_is_refused_without_a_principal()
    {
        using var client = Client();

        (await client.GetAsync("/api/me")).StatusCode.Should().Be(HttpStatusCode.Unauthorized,
            "who-am-I must not answer an anonymous caller either");
    }

    [Fact]
    public async Task The_health_probe_is_not_behind_the_api_rule()
    {
        using var client = Client();

        var response = await client.GetAsync("/healthz");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task Production_defaults_to_the_protected_mode()
    {
        // Le défaut ne doit jamais être « ouvert » : hors Development, aucune configuration
        // explicite ne signifie EasyAuth. C'est la leçon du serveur MCP resté en DevAuth.
        Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", "Production");
        try
        {
            var app = AdminApiFactory.BuildApp([], new Dictionary<string, string?>
            {
                ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
            });
            app.Urls.Add("http://127.0.0.1:0");
            await app.StartAsync();
            var url = app.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First();

            using var client = new HttpClient { BaseAddress = new Uri(url) };
            var response = await client.GetAsync("/api/tenants");

            response.StatusCode.Should().Be(HttpStatusCode.Unauthorized,
                "an unconfigured production host must refuse, never serve in the clear");
            await app.DisposeAsync();
        }
        finally
        {
            Environment.SetEnvironmentVariable("ASPNETCORE_ENVIRONMENT", null);
        }
    }

    [Fact]
    public void A_malformed_principal_header_is_treated_as_anonymous()
    {
        EasyAuthPrincipal.FromHeader("not-base64!!").Should().BeNull();
        EasyAuthPrincipal.FromHeader(null).Should().BeNull();
        EasyAuthPrincipal.FromHeader(Convert.ToBase64String(Encoding.UTF8.GetBytes("{}"))).Should().BeNull(
            "no claims means no identity — we never invent one");
    }
}
