using System.Net;
using System.Net.Http.Json;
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
/// F-604 : le cadrage par ESN. Un administrateur d'ESN ne voit et n'onboarde que **ses** clients ;
/// l'éditeur (`D365ConsultantAgent.Admin`) traverse le cadrage. L'ESN se déduit de l'annuaire Entra du jeton
/// (`tid`), jamais d'un choix de l'appelant — « une ESN ne voit jamais une autre ».
/// </summary>
[Collection("postgres")]
public class EsnScopingTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public EsnScopingTests(PostgresContainerFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        _app = AdminApiFactory.BuildApp([], new Dictionary<string, string?>
        {
            ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
            ["D365ConsultantAgent:Console:AuthMode"] = "EasyAuth",
            // Ces tests couvrent la voie **fédérée** (tid → ESN, ADR-013), conservée en option.
            ["D365ConsultantAgent:Federated:Enabled"] = "true",
        });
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

    private static string Principal(string? tid, params string[] roles)
    {
        var claims = new List<object>();
        foreach (var r in roles)
        {
            claims.Add(new { typ = "roles", val = r });
        }

        claims.Add(new { typ = "name", val = "admin@esn.example" });
        if (tid is not null)
        {
            claims.Add(new { typ = "tid", val = tid });
        }

        var payload = JsonSerializer.Serialize(new { auth_typ = "aad", claims });
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(payload));
    }

    private HttpClient Client(string? tid, params string[] roles)
    {
        var client = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        client.DefaultRequestHeaders.Add(EasyAuthPrincipal.HeaderName, Principal(tid, roles));
        return client;
    }

    // F-1005 : un principal identifié par son **oid** (annuaire unique) — le mode par défaut ADR-015.
    private HttpClient OidClient(string oid, params string[] roles)
    {
        var claims = roles.Select(r => (object)new { typ = "roles", val = r }).ToList();
        claims.Add(new { typ = "name", val = "admin@esn.example" });
        claims.Add(new { typ = "http://schemas.microsoft.com/identity/claims/objectidentifier", val = oid });
        var header = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { auth_typ = "aad", claims })));

        var client = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        client.DefaultRequestHeaders.Add(EasyAuthPrincipal.HeaderName, header);
        return client;
    }

    private sealed record TenantRow(string Schema, string DisplayName);

    private static async Task<List<TenantRow>> Tenants(HttpClient client)
    {
        var response = await client.GetAsync("/api/tenants");
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<List<TenantRow>>())!;
    }

    private sealed record EsnRow(Guid Id, int ShortId, string Name, string? EntraTenantId, int ClientCount, string Isolation);

    private static async Task<List<EsnRow>> Esns(HttpClient client)
    {
        var response = await client.GetAsync("/api/esns");
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<List<EsnRow>>())!;
    }

    [Fact]
    public async Task An_esn_admin_sees_and_onboards_only_its_own_clients()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var (esnA, tidA) = ($"ESN-A-{suffix}", $"tid-a-{suffix}");
        var (esnB, tidB) = ($"ESN-B-{suffix}", $"tid-b-{suffix}");
        var (clientA, clientB) = ($"a{suffix}", $"b{suffix}");

        // L'éditeur crée deux ESN et leur correspondance annuaire Entra (`tid`).
        using var editor = Client(null, ConsoleRoles.D365ConsultantAgentAdmin);
        foreach (var (name, tid) in new[] { (esnA, tidA), (esnB, tidB) })
        {
            (await editor.PostAsJsonAsync("/api/esn", new { name, entraTenantId = tid }))
                .EnsureSuccessStatusCode();
        }

        // Chaque admin d'ESN onboarde un client — rattaché à SON ESN via son `tid`.
        using var adminA = Client(tidA, ConsoleRoles.EsnAdmin);
        (await adminA.PostAsJsonAsync("/api/tenants", new { schema = clientA, displayName = "Client A" }))
            .EnsureSuccessStatusCode();
        using var adminB = Client(tidB, ConsoleRoles.EsnAdmin);
        (await adminB.PostAsJsonAsync("/api/tenants", new { schema = clientB, displayName = "Client B" }))
            .EnsureSuccessStatusCode();

        // L'admin d'ESN A ne voit QUE son client, jamais celui d'ESN B.
        var seenByA = await Tenants(adminA);
        seenByA.Should().Contain(t => t.Schema == clientA);
        seenByA.Should().NotContain(t => t.Schema == clientB, "une ESN ne voit jamais les clients d'une autre");

        // L'éditeur, lui, traverse le cadrage : il voit les deux.
        var seenByEditor = await Tenants(editor);
        seenByEditor.Should().Contain(t => t.Schema == clientA).And.Contain(t => t.Schema == clientB);
    }

    [Fact]
    public async Task An_admin_without_an_esn_mapping_sees_nothing()
    {
        // Rôle d'ESN valide mais `tid` non rattaché à une ESN → aucun client visible (refus par défaut).
        using var orphan = Client($"tid-unmapped-{Guid.NewGuid():N}", ConsoleRoles.EsnAdmin);

        (await Tenants(orphan)).Should().BeEmpty();
    }

    [Fact]
    public async Task An_esn_admin_cannot_reach_another_esns_client_by_direct_url()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var (tidA, tidB) = ($"tid-a-{suffix}", $"tid-b-{suffix}");
        var clientB = $"b{suffix}";

        using var editor = Client(null, ConsoleRoles.D365ConsultantAgentAdmin);
        (await editor.PostAsJsonAsync("/api/esn", new { name = $"ESN-A-{suffix}", entraTenantId = tidA })).EnsureSuccessStatusCode();
        (await editor.PostAsJsonAsync("/api/esn", new { name = $"ESN-B-{suffix}", entraTenantId = tidB })).EnsureSuccessStatusCode();

        using var adminB = Client(tidB, ConsoleRoles.EsnAdmin);
        (await adminB.PostAsJsonAsync("/api/tenants", new { schema = clientB, displayName = "Client B" })).EnsureSuccessStatusCode();

        // L'admin d'ESN A ne peut PAS atteindre une sous-ressource du client d'ESN B, même en URL directe.
        using var adminA = Client(tidA, ConsoleRoles.EsnAdmin);
        (await adminA.GetAsync($"/api/tenants/{clientB}/profile")).StatusCode
            .Should().Be(HttpStatusCode.NotFound, "404 plutôt que 403 : ne pas révéler l'existence d'un client d'une autre ESN");

        // L'admin d'ESN B, lui, y accède (le client est le sien).
        (await adminB.GetAsync($"/api/tenants/{clientB}/profile")).StatusCode
            .Should().NotBe(HttpStatusCode.NotFound);
    }

    // --- Cadrage par identité → ESN (F-1005, annuaire unique / défaut ADR-015) -----------

    private sealed record EsnCreated(Guid Id);

    [Fact]
    public async Task An_esn_admin_is_scoped_by_its_identity_mapping_not_the_tid()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var (oidA, oidB) = ($"oid-a-{suffix}", $"oid-b-{suffix}");
        var (clientA, clientB) = ($"a{suffix}", $"b{suffix}");

        using var editor = Client(null, ConsoleRoles.D365ConsultantAgentAdmin);
        var esnA = (await (await editor.PostAsJsonAsync("/api/esn", new { name = $"ESN-A-{suffix}" })).Content.ReadFromJsonAsync<EsnCreated>())!;
        var esnB = (await (await editor.PostAsJsonAsync("/api/esn", new { name = $"ESN-B-{suffix}" })).Content.ReadFromJsonAsync<EsnCreated>())!;

        // L'éditeur rattache chaque admin (oid) à SON ESN — pas de tid, annuaire unique.
        (await editor.PostAsJsonAsync($"/api/esn/{esnA.Id}/identities", new { identityId = oidA, displayName = "Admin A" })).EnsureSuccessStatusCode();
        (await editor.PostAsJsonAsync($"/api/esn/{esnB.Id}/identities", new { identityId = oidB, displayName = "Admin B" })).EnsureSuccessStatusCode();

        // Chaque admin (identifié par son oid) onboarde un client dans SON espace.
        using var adminA = OidClient(oidA, ConsoleRoles.EsnAdmin);
        (await adminA.PostAsJsonAsync("/api/tenants", new { schema = clientA, displayName = "Client A" })).EnsureSuccessStatusCode();
        using var adminB = OidClient(oidB, ConsoleRoles.EsnAdmin);
        (await adminB.PostAsJsonAsync("/api/tenants", new { schema = clientB, displayName = "Client B" })).EnsureSuccessStatusCode();

        // L'admin A ne voit QUE son client — le cadrage vient de l'oid, jamais du tid partagé.
        var seenByA = await Tenants(adminA);
        seenByA.Should().Contain(t => t.Schema == clientA);
        seenByA.Should().NotContain(t => t.Schema == clientB, "une ESN ne voit jamais les clients d'une autre");
    }

    // --- Connecteur d'env : URL /mcp/{esnId}/{envCode} (F-1004) --------------------------

    private sealed record TenantWithConnector(string Schema, string? ConnectorPath);

    [Fact]
    public async Task Onboarding_yields_a_connector_path_and_refuses_a_duplicate_env_code()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var oid = $"oid-{suffix}";

        using var editor = Client(null, ConsoleRoles.D365ConsultantAgentAdmin);
        var esn = (await (await editor.PostAsJsonAsync("/api/esn", new { name = $"ESN-{suffix}" })).Content.ReadFromJsonAsync<EsnCreated>())!;
        (await editor.PostAsJsonAsync($"/api/esn/{esn.Id}/identities", new { identityId = oid })).EnsureSuccessStatusCode();

        var shortId = (await Esns(editor)).Single(e => e.Id == esn.Id).ShortId;

        // L'admin d'ESN onboarde un env avec un code : l'URL de connecteur en découle.
        using var admin = OidClient(oid, ConsoleRoles.EsnAdmin);
        (await admin.PostAsJsonAsync("/api/tenants", new { schema = $"e{suffix}", displayName = "Env", envCode = "Prod" }))
            .EnsureSuccessStatusCode();

        var response = await admin.GetAsync("/api/tenants");
        response.EnsureSuccessStatusCode();
        var tenants = (await response.Content.ReadFromJsonAsync<List<TenantWithConnector>>())!;
        tenants.Should().ContainSingle(t => t.Schema == $"e{suffix}")
            .Which.ConnectorPath.Should().Be($"/mcp/{shortId}/prod",
                "l'URL = ID court de l'ESN + code d'env normalisé");

        // Doublon du code dans la MÊME ESN → 409 avec message clair.
        var duplicate = await admin.PostAsJsonAsync("/api/tenants", new { schema = $"e2{suffix}", displayName = "Env 2", envCode = "prod" });
        duplicate.StatusCode.Should().Be(HttpStatusCode.Conflict, "le code d'env est unique par ESN");
        (await duplicate.Content.ReadAsStringAsync()).Should().Contain("existe déjà");
    }

    [Fact]
    public async Task An_editor_onboarding_a_client_gets_a_working_connector_and_can_repair_an_orphan()
    {
        // Vécu en réel le 22/07 : l'éditeur (qui n'a pas d'ESN propre) onboardait un client sans
        // préciser laquelle → client **orphelin**, donc sans connecteur, et **aucun moyen de le
        // rattacher ensuite**. Les deux moitiés du correctif sont verrouillées ici.
        var suffix = Guid.NewGuid().ToString("N")[..6];
        using var editor = Client(null, ConsoleRoles.D365ConsultantAgentAdmin);
        var esn = (await (await editor.PostAsJsonAsync("/api/esn", new { name = $"ESN-{suffix}" })).Content.ReadFromJsonAsync<EsnCreated>())!;
        var shortId = (await Esns(editor)).Single(e => e.Id == esn.Id).ShortId;

        // (a) L'éditeur qui PRÉCISE l'ESN obtient un client directement exploitable.
        (await editor.PostAsJsonAsync("/api/tenants", new { schema = $"ok{suffix}", displayName = "OK", esnId = esn.Id, envCode = "prod" }))
            .EnsureSuccessStatusCode();
        (await editor.GetFromJsonAsync<List<TenantWithConnector>>("/api/tenants"))!
            .Single(t => t.Schema == $"ok{suffix}").ConnectorPath.Should().Be($"/mcp/{shortId}/prod");

        // (b) Un client créé SANS ESN reste réparable — il ne part pas à la poubelle.
        (await editor.PostAsJsonAsync("/api/tenants", new { schema = $"orph{suffix}", displayName = "Orphelin" }))
            .EnsureSuccessStatusCode();
        (await editor.GetFromJsonAsync<List<TenantWithConnector>>("/api/tenants"))!
            .Single(t => t.Schema == $"orph{suffix}").ConnectorPath.Should().BeNull("sans ESN, pas de connecteur");

        (await editor.PutAsJsonAsync($"/api/tenants/orph{suffix}/esn", new { esnId = esn.Id, envCode = "recette" }))
            .EnsureSuccessStatusCode();
        (await editor.GetFromJsonAsync<List<TenantWithConnector>>("/api/tenants"))!
            .Single(t => t.Schema == $"orph{suffix}").ConnectorPath.Should().Be($"/mcp/{shortId}/recette",
                "le rattachement après coup rend le client exploitable, sans le recréer");
    }

    // --- Console Éditeur : annuaire des ESN (F-803) --------------------------------------

    [Fact]
    public async Task The_editor_directory_lists_esns_with_their_client_count()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var (esn, tid, client) = ($"ESN-{suffix}", $"tid-{suffix}", $"c{suffix}");

        using var editor = Client(null, ConsoleRoles.D365ConsultantAgentAdmin);
        (await editor.PostAsJsonAsync("/api/esn", new { name = esn, entraTenantId = tid })).EnsureSuccessStatusCode();
        using var admin = Client(tid, ConsoleRoles.EsnAdmin);
        (await admin.PostAsJsonAsync("/api/tenants", new { schema = client, displayName = "Client" })).EnsureSuccessStatusCode();

        var row = (await Esns(editor)).Single(e => e.Name == esn);
        row.ClientCount.Should().Be(1);
        row.Isolation.Should().Be("shared", "sans coffre ni conteneur dédiés, l'ESN partage les ressources mutualisées");
    }

    [Fact]
    public async Task An_esn_admin_only_sees_its_own_esn_in_the_directory()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var (tidA, tidB) = ($"tid-a-{suffix}", $"tid-b-{suffix}");

        using var editor = Client(null, ConsoleRoles.D365ConsultantAgentAdmin);
        (await editor.PostAsJsonAsync("/api/esn", new { name = $"ESN-A-{suffix}", entraTenantId = tidA })).EnsureSuccessStatusCode();
        (await editor.PostAsJsonAsync("/api/esn", new { name = $"ESN-B-{suffix}", entraTenantId = tidB })).EnsureSuccessStatusCode();

        using var adminA = Client(tidA, ConsoleRoles.EsnAdmin);
        (await Esns(adminA)).Should().OnlyContain(e => e.EntraTenantId == tidA,
            "un Esn.Admin ne voit que sa propre ESN dans l'annuaire, jamais une autre");
    }

    [Fact]
    public async Task An_esn_admin_cannot_read_another_esns_usage()
    {
        var suffix = Guid.NewGuid().ToString("N")[..6];
        var (tidA, tidB) = ($"tid-a-{suffix}", $"tid-b-{suffix}");

        using var editor = Client(null, ConsoleRoles.D365ConsultantAgentAdmin);
        (await editor.PostAsJsonAsync("/api/esn", new { name = $"ESN-A-{suffix}", entraTenantId = tidA })).EnsureSuccessStatusCode();
        (await editor.PostAsJsonAsync("/api/esn", new { name = $"ESN-B-{suffix}", entraTenantId = tidB })).EnsureSuccessStatusCode();
        var esnB = (await Esns(editor)).Single(e => e.EntraTenantId == tidB);

        // L'usage par ESN est une donnée de facturation : un Esn.Admin ne lit jamais celui d'une autre.
        using var adminA = Client(tidA, ConsoleRoles.EsnAdmin);
        (await adminA.GetAsync($"/api/esns/{esnB.Id}/usage?month=2026-07")).StatusCode
            .Should().Be(HttpStatusCode.NotFound, "404 : ne pas révéler l'usage d'une autre ESN");

        // L'éditeur, lui, traverse le cadrage.
        (await editor.GetAsync($"/api/esns/{esnB.Id}/usage?month=2026-07")).StatusCode
            .Should().Be(HttpStatusCode.OK);
    }
}
