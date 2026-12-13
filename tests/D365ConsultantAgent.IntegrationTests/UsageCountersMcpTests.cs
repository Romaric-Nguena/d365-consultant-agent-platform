using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using D365ConsultantAgent.AdminApi;
using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.ControlPlane.Repositories;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Mcp;
using D365ConsultantAgent.Mcp.Tenancy;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-403 acceptance criterion: a demo run driven through the MCP server produces EXACT usage
/// counters — every billed write-tool call matches the append-only journal, tool by tool —
/// plus one typed RunCompleted at closure; the monthly report (Markdown + CSV) is generated
/// by the AdminApi from the same database.
/// </summary>
[Collection("postgres")]
public class UsageCountersMcpTests : IAsyncLifetime
{
    private sealed class StubGateway : DataverseGatewayStubBase
    {
        private readonly Guid _tableId = Guid.NewGuid();

        public override Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DataversePublisher>>(
                [new DataversePublisher(Guid.NewGuid(), "d365agenttest", "D365ConsultantAgent Test", "fft", false)]);

        public override Task<Guid> CreateSolutionAsync(DataverseSolutionSpec spec, CancellationToken ct = default) =>
            Task.FromResult(Guid.NewGuid());

        public override Task<DataversePublisher> GetSolutionPublisherAsync(string solution, CancellationToken ct = default) =>
            Task.FromResult(new DataversePublisher(Guid.NewGuid(), "d365agenttest", "D365ConsultantAgent Test", "fft", false));

        public override Task<DataverseTableCreation> CreateTableAsync(DataverseTableSpec spec, CancellationToken ct = default) =>
            Task.FromResult(new DataverseTableCreation(_tableId, Guid.NewGuid(), spec.SchemaName.ToLowerInvariant()));

        public override Task<Guid> CreateColumnAsync(DataverseColumnSpec spec, CancellationToken ct = default) =>
            Task.FromResult(Guid.NewGuid());

        public override Task AddSolutionComponentAsync(string s, int t, Guid c, bool a, bool d, CancellationToken ct = default) =>
            Task.CompletedTask;

        public override Task<IReadOnlyList<SolutionComponentInfo>> GetSolutionComponentsAsync(string solution, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SolutionComponentInfo>>([new(_tableId, 1, 0)]);

        public override Task<byte[]> ExportSolutionAsync(string solution, CancellationToken ct = default) =>
            Task.FromResult(Encoding.UTF8.GetBytes("zip"));

        public override Task DeleteSolutionAsync(string solution, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private const string Tenant = "usage_full";
    private const string Plan = """{"workItem":"WI-403","steps":"demo"}""";

    private readonly PostgresContainerFixture _fixture;
    private WebApplication? _mcpApp;
    private WebApplication? _adminApp;
    private HttpClient _admin = new();
    private string _mcpUrl = string.Empty;

    public UsageCountersMcpTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);
        await using (var db = CreateDb())
        {
            await new ClientProfileRepository(db).UpsertAsync(new ClientProfile
            {
                Name = "Usage Full",
                DefaultPublisher = "d365agenttest",
                AllowedPublishersJson = """["d365agenttest"]""",
            });
        }

        _mcpApp = McpAppFactory.BuildHttpApp(
            [],
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
                ["D365ConsultantAgent:Artifacts:Root"] = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N")),
            },
            services => services.AddSingleton<IDataverseGateway>(new StubGateway()));
        _mcpApp.Urls.Add("http://127.0.0.1:0");
        await _mcpApp.StartAsync();
        _mcpUrl = _mcpApp.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();

        _adminApp = AdminApiFactory.BuildApp(
            [],
            new Dictionary<string, string?> { ["D365ConsultantAgent:Console:AuthMode"] = "DevAuth",
                ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString });
        _adminApp.Urls.Add("http://127.0.0.1:0");
        await _adminApp.StartAsync();
        _admin = new HttpClient
        {
            BaseAddress = new Uri(_adminApp.Services.GetRequiredService<IServer>()
                .Features.Get<IServerAddressesFeature>()!.Addresses.First()),
        };
    }

    public async Task DisposeAsync()
    {
        _admin.Dispose();
        if (_mcpApp is not null)
        {
            await _mcpApp.DisposeAsync();
        }

        if (_adminApp is not null)
        {
            await _adminApp.DisposeAsync();
        }
    }

    private ControlPlaneDbContext CreateDb() =>
        new(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, Tenant));

    private static string Text(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().First().Text;

    [Fact]
    public async Task Demo_run_produces_exact_counters_and_a_monthly_report()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{_mcpUrl}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { [TenantResolutionMiddleware.TenantHeaderName] = Tenant },
        });
        await using var client = await McpClient.CreateAsync(transport);

        // --- Demo run: intake → lock → G1 → FIX → table → column OK → column refused → G2 → closure.
        var runId = JsonDocument.Parse(Text(await client.CallToolAsync("start_run", new Dictionary<string, object?>
        {
            ["workItemId"] = "WI-403", ["runType"] = "evolution",
        }))).RootElement.GetProperty("runId").GetString()!;
        var planHash = PlanHash.Compute(Plan);
        await client.CallToolAsync("acquire_component_locks", new Dictionary<string, object?>
        {
            ["runId"] = runId,
            ["components"] = new object[] { new { componentType = "table", componentId = "fft_dossier" } },
        });
        await client.CallToolAsync("record_approval", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["gate"] = "g1", ["planJson"] = Plan, ["approvedBy"] = "consultant@consultancy.example",
        });

        (await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "usage_demo",
        })).IsError.Should().NotBe(true);
        (await client.CallToolAsync("create_table", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["schemaName"] = "fft_dossier", ["displayName"] = "Dossier",
        })).IsError.Should().NotBe(true);
        (await client.CallToolAsync("create_column", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["table"] = "fft_dossier", ["schemaName"] = "fft_delayint", ["displayName"] = "Delai", ["type"] = "integer",
        })).IsError.Should().NotBe(true);

        // One REFUSED billable call (naming convention) — must be counted too.
        (await client.CallToolAsync("create_column", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["table"] = "fft_dossier", ["schemaName"] = "fft_delay", ["displayName"] = "Delai", ["type"] = "integer",
        })).IsError.Should().BeTrue();

        await client.CallToolAsync("record_approval", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["gate"] = "g2", ["planJson"] = Plan + " ", ["approvedBy"] = "lead@consultancy.example",
        });
        (await client.CallToolAsync("close_run_post_promotion", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = PlanHash.Compute(Plan + " "), ["releaseSolution"] = "REL_Sales",
        })).IsError.Should().NotBe(true);

        // --- Criterion 1: counters EXACTLY match the journal, tool by tool.
        await using var db = CreateDb();
        var run = Guid.Parse(runId);
        var journalWrites = (await new ActionLogStore(db).GetByRunAsync(run))
            .Where(e => WriteToolGate.BuiltInWriteToolNames.Contains(e.ToolName)
                && e.Outcome is ActionOutcome.Success or ActionOutcome.Refused)
            .ToList();
        var usage = await db.UsageRecords.Where(u => u.RunId == run).ToListAsync();

        journalWrites.Should().HaveCount(5, "FIX + table + column + refused column + closure");
        usage.Count(u => u.Kind == UsageKind.WriteToolCall)
            .Should().Be(journalWrites.Count, "every billed write call matches a journal entry");
        usage.Count(u => u.Kind == UsageKind.WriteToolCall && u.MetadataJson!.Contains("refused"))
            .Should().Be(journalWrites.Count(e => e.Outcome == ActionOutcome.Refused));

        var completed = usage.Should().ContainSingle(u => u.Kind == UsageKind.RunCompleted).Subject;
        completed.Unit.Should().Be("run");
        completed.MetadataJson.Should().Contain("Evolution", "the run type prices the ticket");

        // --- Criterion 2: monthly report generated (Markdown + CSV) from the same numbers.
        var month = DateTime.UtcNow.ToString("yyyy-MM");
        var markdown = await _admin.GetStringAsync($"/api/tenants/{Tenant}/usage/report?month={month}");
        markdown.Should().Contain($"# Rapport de consommation — {Tenant} — {month}")
            .And.Contain("| RunCompleted | run | 1 | 1 |")
            .And.Contain($"| WriteToolCall | call | {journalWrites.Count} | {journalWrites.Count} |")
            .And.Contain("## Détail par ticket")
            .And.Contain("| WI-403 | WriteToolCall | call |");

        var csv = await _admin.GetStringAsync($"/api/tenants/{Tenant}/usage/export?month={month}");
        csv.Should().Contain($"{Tenant};{month};RunCompleted;run;1;1")
            .And.Contain($"{Tenant};{month};WriteToolCall;call;{journalWrites.Count};{journalWrites.Count}");
    }
}
