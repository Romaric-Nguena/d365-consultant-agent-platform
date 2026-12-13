using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using D365ConsultantAgent.AdminApi;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Mcp;
using D365ConsultantAgent.Mcp.Tenancy;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-401: onboarding through the AdminApi, then the MCP server operates the new tenants; a
/// suspended tenant refuses every write tool INSTANTLY (central gate) while reads keep
/// working; connections store secret POINTERS only (I9) and rotation swaps the pointers.
/// </summary>
[Collection("postgres")]
public class AdminApiTests : IAsyncLifetime
{
    private sealed class StubGateway : DataverseGatewayStubBase
    {
        public override Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DataversePublisher>>(
                [new DataversePublisher(Guid.NewGuid(), "d365agenttest", "D365ConsultantAgent Test", "fft", false)]);

        public override Task<Guid> CreateSolutionAsync(DataverseSolutionSpec spec, CancellationToken ct = default) =>
            Task.FromResult(Guid.NewGuid());
    }

    private const string Plan = """{"workItem":"WI-1","steps":[{"op":"create_fix_solution"}]}""";

    private readonly PostgresContainerFixture _fixture;
    private WebApplication? _adminApp;
    private WebApplication? _mcpApp;
    private HttpClient _admin = new();
    private string _mcpUrl = string.Empty;

    public AdminApiTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _adminApp = AdminApiFactory.BuildApp(
            [],
            new Dictionary<string, string?>
            {
                ["D365ConsultantAgent:Console:AuthMode"] = "DevAuth",
                ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
                ["Esn:Name"] = "Contoso (exemple)",
            });
        _adminApp.Urls.Add("http://127.0.0.1:0");
        await _adminApp.StartAsync();
        var adminUrl = _adminApp.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();
        _admin = new HttpClient { BaseAddress = new Uri(adminUrl) };

        _mcpApp = McpAppFactory.BuildHttpApp(
            [],
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
            },
            services => services.AddSingleton<IDataverseGateway>(new StubGateway()));
        _mcpApp.Urls.Add("http://127.0.0.1:0");
        await _mcpApp.StartAsync();
        _mcpUrl = _mcpApp.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    public async Task DisposeAsync()
    {
        _admin.Dispose();
        if (_adminApp is not null)
        {
            await _adminApp.DisposeAsync();
        }

        if (_mcpApp is not null)
        {
            await _mcpApp.DisposeAsync();
        }
    }

    private async Task<McpClient> McpAsync(string tenant)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{_mcpUrl}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { [TenantResolutionMiddleware.TenantHeaderName] = tenant },
        });
        return await McpClient.CreateAsync(transport);
    }

    private static string Text(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().First().Text;


    /// <summary>
    /// En DevAuth l'API n'authentifie **personne** : elle ne doit donc annoncer personne. Un nom
    /// de façade dans le menu compte donnerait à un mode volontairement ouvert l'apparence d'une
    /// session identifiée — exactement là où la confusion est dangereuse.
    /// </summary>
    [Fact]
    public async Task Devauth_announces_no_user_rather_than_a_plausible_one()
    {
        var me = await _admin.GetFromJsonAsync<JsonElement>("/api/me");

        me.GetProperty("authMode").GetString().Should().Be("DevAuth");
        me.GetProperty("userName").ValueKind.Should().Be(JsonValueKind.Null);
        me.GetProperty("userEmail").ValueKind.Should().Be(JsonValueKind.Null);
    }

    /// <summary>
    /// Proposition #29 : suspendre une **organisation** coupe l'écriture sur tous ses
    /// environnements, sans avoir à les suspendre un par un. F-803 avait refusé de livrer ce drapeau
    /// seul — affiché mais non appliqué, il aurait été cosmétique et trompeur. Ce test vérifie
    /// justement qu'il est **appliqué par la garde d'écriture**, pas seulement stocké.
    /// </summary>
    [Fact]
    public async Task Suspending_the_organisation_cuts_writes_on_its_environments()
    {
        const string schema = "org_gate";
        (await _admin.PostAsJsonAsync("/api/tenants", new
        {
            schema, displayName = "Org Gate", defaultPublisher = "d365agenttest",
            allowedPublishers = new[] { "d365agenttest" },
        })).EnsureSuccessStatusCode();

        var organisation = await AttachOrganisationAsync(schema);

        await using var client = await McpAsync(schema);
        var (runId, planHash) = await StartApprovedRunAsync(client, "WI-ORG");

        (await _admin.PostAsync($"/api/esns/{organisation}/suspend", null)).EnsureSuccessStatusCode();
        var refused = await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "org_suspended",
        });
        refused.IsError.Should().BeTrue("l'organisation propriétaire est suspendue");
        Text(refused).Should().Contain("ORGANISATION");

        // Les lectures continuent : suspendre coupe l'écriture, pas la consultation.
        (await client.CallToolAsync("get_client_profile")).IsError.Should().NotBe(true);

        // Réversible : lever la suspension rend l'écriture, sans réonboarder.
        (await _admin.PostAsync($"/api/esns/{organisation}/resume", null)).EnsureSuccessStatusCode();
        var resumed = await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "org_resumed",
        });
        resumed.IsError.Should().NotBe(true, because: Text(resumed));
    }

    /// <summary>
    /// #82 — <b>archiver n'est pas suspendre</b>. Suspendu est temporaire et on compte reprendre ;
    /// archivé est définitif : la mission est finie, l'environnement jetable est mort. Après cinq
    /// itérations, la console montrait cinq clients dont un seul vivait.
    /// </summary>
    [Fact]
    public async Task Archiver_un_client_le_sort_des_listes_sans_rien_detruire()
    {
        const string schema = "arch_gate";
        (await _admin.PostAsJsonAsync("/api/tenants", new
        {
            schema, displayName = "Archive Gate", defaultPublisher = "d365agenttest",
            allowedPublishers = new[] { "d365agenttest" },
        })).EnsureSuccessStatusCode();

        await using var client = await McpAsync(schema);
        var (runId, planHash) = await StartApprovedRunAsync(client, "WI-ARCH");

        (await _admin.PostAsync($"/api/tenants/{schema}/archive", null)).EnsureSuccessStatusCode();

        // 1. Il sort de la liste par defaut...
        var visibles = await _admin.GetFromJsonAsync<JsonElement>("/api/tenants");
        visibles.EnumerateArray().Should().NotContain(t => t.GetProperty("schema").GetString() == schema);

        // 2. ...mais rien n'est detruit : il revient sur demande, avec sa date.
        var toutes = await _admin.GetFromJsonAsync<JsonElement>("/api/tenants?includeArchived=true");
        var archive = toutes.EnumerateArray().Single(t => t.GetProperty("schema").GetString() == schema);
        archive.GetProperty("archivedAtUtc").ValueKind.Should().NotBe(JsonValueKind.Null,
            "« depuis quand ? » est la seule question qu'on se pose devant une archive");

        // 3. L'ecriture est coupee, et le refus ne dit PAS « suspendu » : le geste de reprise n'est
        //    pas le meme — on ne reprend pas une mission finie, on la rouvre.
        var refuse = await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "apres_archive",
        });
        refuse.IsError.Should().BeTrue();
        Text(refuse).Should().Contain("ARCHIVED").And.NotContain("SUSPENDED");

        // 4. La consultation, elle, continue : l'historique reste lisible.
        (await client.CallToolAsync("get_client_profile")).IsError.Should().NotBe(true);

        // 5. Reversible.
        (await _admin.PostAsync($"/api/tenants/{schema}/unarchive", null)).EnsureSuccessStatusCode();
        var rouvert = await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "apres_reouverture",
        });
        rouvert.IsError.Should().NotBe(true, because: Text(rouvert));
    }

    /// <summary>Crée une organisation, y rattache l'environnement, et rend son id.</summary>
    private async Task<Guid> AttachOrganisationAsync(string schema)
    {
        var created = await _admin.PostAsJsonAsync("/api/esn", new { name = $"org-{Guid.NewGuid():N}"[..14] });
        created.EnsureSuccessStatusCode();
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        (await _admin.PutAsJsonAsync($"/api/tenants/{schema}/esn", new { esnId = id })).EnsureSuccessStatusCode();
        return id;
    }

    private async Task<(string RunId, string PlanHash)> StartApprovedRunAsync(McpClient client, string workItem)
    {
        var runId = JsonDocument.Parse(Text(await client.CallToolAsync("start_run", new Dictionary<string, object?>
        {
            ["workItemId"] = workItem,
        }))).RootElement.GetProperty("runId").GetString()!;
        await client.CallToolAsync("record_approval", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["gate"] = "g1", ["planJson"] = Plan, ["approvedBy"] = "admin@consultancy.example",
        });
        return (runId, D365ConsultantAgent.Core.Domain.PlanHash.Compute(Plan));
    }

    [Fact]
    public async Task Runs_locks_and_monthly_usage_with_csv_export()
    {
        // Onboard, then produce real activity through the MCP server (run + lock + writes).
        (await _admin.PostAsJsonAsync("/api/tenants", new
        {
            schema = "usage_t", displayName = "Usage T", defaultPublisher = "d365agenttest",
            allowedPublishers = new[] { "d365agenttest" },
        })).EnsureSuccessStatusCode();

        await using (var client = await McpAsync("usage_t"))
        {
            var (runId, planHash) = await StartApprovedRunAsync(client, "WI-42");
            await client.CallToolAsync("acquire_component_locks", new Dictionary<string, object?>
            {
                ["runId"] = runId,
                ["components"] = new object[] { new { componentType = "table", componentId = "fft_dossier" } },
            });
            (await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
            {
                ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "usage",
            })).IsError.Should().NotBe(true);
        }

        // Runs: the console sees the in-progress run.
        var runs = await _admin.GetFromJsonAsync<JsonElement>("/api/tenants/usage_t/runs");
        var run = runs.EnumerateArray().Should().ContainSingle().Subject;
        run.GetProperty("workItemId").GetString().Should().Be("WI-42");
        // #47 : l'ecran Suivi doit voir OU EN EST le run, pas l'etat ou il a commence. Ce run a
        // recu son approbation G1 juste au-dessus — il est donc en implementation, et c'est
        // precisement ce que la console affichait faux jusqu'au 15/08/2026.
        run.GetProperty("state").GetString().Should().Be("Implementation",
            "le G1 a ete accorde plus haut : l'etat doit le refleter");
        run.GetProperty("fixSolutionUniqueName").GetString().Should().StartWith("FIX_");

        // Locks: the held component is visible.
        var locks = await _admin.GetFromJsonAsync<JsonElement>("/api/tenants/usage_t/locks");
        locks.EnumerateArray().Should().ContainSingle()
            .Which.GetProperty("componentId").GetString().Should().Be("fft_dossier");

        // Usage: the write call was billed; the monthly aggregate reflects it.
        var month = DateTime.UtcNow.ToString("yyyy-MM");
        var usage = await _admin.GetFromJsonAsync<JsonElement>($"/api/tenants/usage_t/usage?month={month}");
        var row = usage.EnumerateArray().Should().ContainSingle().Subject;
        row.GetProperty("kind").GetString().Should().Be("WriteToolCall");
        row.GetProperty("calls").GetInt32().Should().Be(1);

        (await _admin.GetAsync($"/api/tenants/usage_t/usage?month=not-a-month")).StatusCode
            .Should().Be(HttpStatusCode.BadRequest);

        // CSV export (acceptance criterion: « exporter l'usage du mois »).
        var export = await _admin.GetAsync($"/api/tenants/usage_t/usage/export?month={month}");
        export.EnsureSuccessStatusCode();
        export.Content.Headers.ContentType!.MediaType.Should().Be("text/csv");
        var csv = await export.Content.ReadAsStringAsync();
        csv.Should().StartWith("tenant;month;kind;unit;calls;quantity")
            .And.Contain($"usage_t;{month};WriteToolCall;call;1;1");
    }

    [Fact]
    public async Task Onboarding_suspension_and_second_tenant_end_to_end()
    {
        // --- Onboarding tenant 1 through the API.
        var created = await _admin.PostAsJsonAsync("/api/tenants", new
        {
            schema = "acme_a", displayName = "ACME A", defaultPublisher = "d365agenttest",
            allowedPublishers = new[] { "d365agenttest" },
        });
        created.StatusCode.Should().Be(HttpStatusCode.Created);

        (await _admin.PostAsJsonAsync("/api/tenants", new { schema = "acme_a", displayName = "Dup" }))
            .StatusCode.Should().Be(HttpStatusCode.Conflict);
        (await _admin.PostAsJsonAsync("/api/tenants", new { schema = "Bad-Name!", displayName = "X" }))
            .StatusCode.Should().Be(HttpStatusCode.BadRequest);

        var tenants = await _admin.GetFromJsonAsync<JsonElement>("/api/tenants");
        tenants.EnumerateArray().Should().Contain(t => t.GetProperty("schema").GetString() == "acme_a");

        // --- The MCP server operates the onboarded tenant (write tool passes the gate).
        await using (var client = await McpAsync("acme_a"))
        {
            var (runId, planHash) = await StartApprovedRunAsync(client, "WI-1");
            var fix = await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
            {
                ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "onboarded",
            });
            fix.IsError.Should().NotBe(true, because: Text(fix));

            // --- Suspension cuts writes INSTANTLY, reads keep working.
            (await _admin.PostAsync("/api/tenants/acme_a/suspend", null)).EnsureSuccessStatusCode();

            var refused = await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
            {
                ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "while_suspended",
            });
            refused.IsError.Should().BeTrue("a suspended tenant refuses every write tool immediately");
            Text(refused).Should().Contain("SUSPENDED");

            var read = await client.CallToolAsync("get_client_profile");
            read.IsError.Should().NotBe(true, "read tools keep working during suspension");
            JsonDocument.Parse(Text(read)).RootElement.GetProperty("isSuspended").GetBoolean().Should().BeTrue();

            // --- Resume restores writes (fresh run: a run only ever carries one FIX).
            (await _admin.PostAsync("/api/tenants/acme_a/resume", null)).EnsureSuccessStatusCode();
            var (runId2, planHash2) = await StartApprovedRunAsync(client, "WI-2");
            var resumed = await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
            {
                ["runId"] = runId2, ["planHash"] = planHash2, ["slug"] = "resumed",
            });
            resumed.IsError.Should().NotBe(true, because: Text(resumed));
        }

        // --- Second tenant, isolated, end to end (acceptance criterion).
        (await _admin.PostAsJsonAsync("/api/tenants", new
        {
            schema = "acme_b", displayName = "ACME B", defaultPublisher = "d365agenttest",
            allowedPublishers = new[] { "d365agenttest" },
        })).StatusCode.Should().Be(HttpStatusCode.Created);

        await using (var clientB = await McpAsync("acme_b"))
        {
            var (runId, planHash) = await StartApprovedRunAsync(clientB, "WI-1");
            var fix = await clientB.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
            {
                ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "tenant_b",
            });
            fix.IsError.Should().NotBe(true, because: Text(fix));
        }

        // --- Profile update + ESN endpoint.
        var updated = await _admin.PutAsJsonAsync("/api/tenants/acme_a/profile", new
        {
            namingConventionsJson = """{"columnPatterns":{"integer":"^[a-z0-9]*nbr$"}}""",
        });
        updated.EnsureSuccessStatusCode();
        var profile = await _admin.GetFromJsonAsync<JsonElement>("/api/tenants/acme_a/profile");
        profile.GetProperty("namingConventionsJson").GetString().Should().Contain("nbr");

        // The PostgreSQL fixture is shared: another test may already have registered an
        // organization. Explicitly register ours instead of relying on an empty registry.
        const string organizationName = "Contoso (exemple)";
        (await _admin.PostAsJsonAsync("/api/esn", new { name = organizationName }))
            .EnsureSuccessStatusCode();
        var organizations = await _admin.GetFromJsonAsync<JsonElement>("/api/esn");
        organizations.ValueKind.Should().Be(JsonValueKind.Array);
        organizations.EnumerateArray().Should().Contain(
            organization => organization.GetProperty("name").GetString() == organizationName);

        // --- Connections: raw secrets refused (I9), pointers stored, rotation swaps them.
        var rawSecret = await _admin.PutAsJsonAsync("/api/tenants/acme_a/connections", new
        {
            dataverse = new { url = "https://org.crm4.dynamics.com", password = "hunter2" },
        });
        rawSecret.StatusCode.Should().Be(HttpStatusCode.BadRequest, "secret VALUES must never be stored");

        (await _admin.PutAsJsonAsync("/api/tenants/acme_a/connections", new
        {
            dataverse = new { url = "https://org.crm4.dynamics.com", authMode = "UsernamePassword", username = "svc@acme.example", secretRef = "Tenants:acme_a:Dataverse" },
            ado = new { orgUrl = "http://127.0.0.1:1", project = "P", repo = "R", patSecretRef = "Tenants:acme_a:AdoPat" },
        })).EnsureSuccessStatusCode();

        (await _admin.PostAsJsonAsync("/api/tenants/acme_a/connections/rotate", new
        {
            dataverseSecretRef = "Tenants:acme_a:Dataverse-v2",
        })).EnsureSuccessStatusCode();

        profile = await _admin.GetFromJsonAsync<JsonElement>("/api/tenants/acme_a/profile");
        profile.GetProperty("connectionsJson").GetString().Should()
            .Contain("Dataverse-v2", "rotation swaps the pointer")
            .And.NotContain("hunter2");

        // --- Connection tests degrade cleanly (no env reachable here).
        var adoTest = await _admin.PostAsJsonAsync("/api/tenants/acme_a/connections/test", new { target = "ado" });
        (await adoTest.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ok").GetBoolean()
            .Should().BeFalse("the PAT pointer resolves to nothing in this test host");
    }
}
