using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using D365ConsultantAgent.AdminApi;
using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.ControlPlane.Repositories;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Mcp.Security;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-902 : les refus d'accès sont **visibles et corrélés**, et une **répétition** lève un signal
/// d'anomalie. Deux sources : la gate d'écriture (I2, suspension) dans <c>ff_actionlog</c> par
/// tenant, et l'authentification (401/403) dans <c>public.ff_access_denied</c> — cadrée par ESN.
/// </summary>
[Collection("postgres")]
public class SecuritySignalsTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public SecuritySignalsTests(PostgresContainerFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        _app = AdminApiFactory.BuildApp([], new Dictionary<string, string?>
        {
            ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
            ["D365ConsultantAgent:Console:AuthMode"] = "EasyAuth",
            ["D365ConsultantAgent:Security:RefusalSpikeThreshold"] = "2",
            // Le cadrage des refus d'auth par annuaire (tid → ESN) est la vue FÉDÉRÉE (ADR-013,
            // optionnelle depuis ADR-015/F-1005) — en annuaire unique, l'éditeur voit tout.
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
        var claims = roles.Select(r => (object)new { typ = "roles", val = r }).ToList();
        claims.Add(new { typ = "name", val = "admin@esn.example" });
        if (tid is not null)
        {
            claims.Add(new { typ = "tid", val = tid });
        }

        return Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { auth_typ = "aad", claims })));
    }

    private HttpClient Client(string? tid, params string[] roles)
    {
        var client = new HttpClient { BaseAddress = new Uri(_baseUrl) };
        client.DefaultRequestHeaders.Add(EasyAuthPrincipal.HeaderName, Principal(tid, roles));
        return client;
    }

    [Fact]
    public async Task Gate_refusals_are_visible_and_a_repetition_flags_a_spike()
    {
        var schema = $"sec{Guid.NewGuid():N}"[..12];
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(schema);

        await using (var db = new ControlPlaneDbContext(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, schema)))
        {
            var store = new ActionLogStore(db);
            await store.AppendAsync(new ActionLogEntry { RunId = Guid.NewGuid(), WorkItemId = "WI-1", ToolName = "create_table", Outcome = ActionOutcome.Refused, Actor = "oid-attacker" });
            await store.AppendAsync(new ActionLogEntry { RunId = Guid.NewGuid(), WorkItemId = "WI-1", ToolName = "create_column", Outcome = ActionOutcome.Refused, Actor = "oid-attacker" });
            await store.AppendAsync(new ActionLogEntry { RunId = Guid.NewGuid(), WorkItemId = "WI-1", ToolName = "create_view", Outcome = ActionOutcome.Success });
        }

        using var editor = Client(null, ConsoleRoles.D365ConsultantAgentAdmin);
        using var response = await editor.GetAsync($"/api/tenants/{schema}/security");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = doc.RootElement;

        root.GetProperty("refusalCount").GetInt32().Should().Be(2, "seuls les refus comptent, pas les succès");
        root.GetProperty("spike").GetBoolean().Should().BeTrue("2 refus atteignent le seuil (2) — anomalie sur répétition");
        root.GetProperty("refusals").GetArrayLength().Should().Be(2);
    }

    [Fact]
    public async Task Auth_denials_are_recorded_and_scoped_to_the_callers_esn()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var (tidA, tidB) = ($"tid-a-{suffix}", $"tid-b-{suffix}");

        var log = new AccessDenialLog(_fixture.ConnectionString);
        await log.RecordAsync(401, "unauthenticated", identity: null, appId: null, esnTenantId: tidA, path: "/mcp");
        await log.RecordAsync(403, "forbidden", identity: "oid-x", appId: null, esnTenantId: tidA, path: "/mcp/esnA/env");
        await log.RecordAsync(403, "forbidden", identity: "oid-y", appId: null, esnTenantId: tidB, path: "/mcp/esnB/env");

        using var editor = Client(null, ConsoleRoles.D365ConsultantAgentAdmin);
        (await editor.PostAsJsonAsync("/api/esn", new { name = $"ESN-A-{suffix}", entraTenantId = tidA })).EnsureSuccessStatusCode();

        // L'éditeur voit les deux annuaires.
        var seenByEditor = await AuthDenials(editor);
        seenByEditor.Should().Contain(d => d.EsnTenantId == tidA).And.Contain(d => d.EsnTenantId == tidB);

        // L'admin d'ESN A ne voit que SES refus (jamais ceux de l'ESN B), et 2 refus → pic (seuil 2).
        using var adminA = Client(tidA, ConsoleRoles.EsnAdmin);
        using var scoped = await adminA.GetAsync("/api/security/auth-denials");
        scoped.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await scoped.Content.ReadAsStringAsync());
        doc.RootElement.GetProperty("count").GetInt32().Should().Be(2, "les 2 refus de l'annuaire de l'appelant, pas ceux d'une autre ESN");
        doc.RootElement.GetProperty("spike").GetBoolean().Should().BeTrue();
        foreach (var d in doc.RootElement.GetProperty("denials").EnumerateArray())
        {
            d.GetProperty("esnTenantId").GetString().Should().Be(tidA, "une ESN ne voit jamais les refus d'une autre");
        }
    }

    [Fact]
    public async Task The_mcp_middleware_records_a_denied_request_and_ignores_the_rest()
    {
        var tid = $"tid-mw-{Guid.NewGuid():N}";
        var log = new AccessDenialLog(_fixture.ConnectionString);
        var caller = new RequestCallerContext { EntraTenantId = tid, UserId = "oid-z" };

        // 403 sur /mcp → journalisé.
        var denied = new AccessDenialMiddleware(ctx => { ctx.Response.StatusCode = StatusCodes.Status403Forbidden; return Task.CompletedTask; });
        var forbidden = new DefaultHttpContext();
        forbidden.Request.Path = "/mcp/esn/env";
        await denied.InvokeAsync(forbidden, log, caller);

        // 401 hors /mcp (ex. /healthz) → ignoré : on ne trace que la surface MCP.
        var elsewhere = new AccessDenialMiddleware(ctx => { ctx.Response.StatusCode = StatusCodes.Status401Unauthorized; return Task.CompletedTask; });
        var health = new DefaultHttpContext();
        health.Request.Path = "/healthz";
        await elsewhere.InvokeAsync(health, log, caller);

        var rows = await log.ListAsync(DateTime.UtcNow.AddMinutes(-5), tid, default);
        rows.Should().ContainSingle("seule la requête /mcp refusée est journalisée")
            .Which.Should().Match<AccessDenial>(d => d.Status == 403 && d.Identity == "oid-z" && d.Path == "/mcp/esn/env");
    }

    private sealed record DenialRow(string? EsnTenantId);

    private static async Task<List<DenialRow>> AuthDenials(HttpClient client)
    {
        using var response = await client.GetAsync("/api/security/auth-denials");
        response.EnsureSuccessStatusCode();
        using var doc = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return doc.RootElement.GetProperty("denials").EnumerateArray()
            .Select(d => new DenialRow(d.TryGetProperty("esnTenantId", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null))
            .ToList();
    }
}
