using System.Text;
using System.Text.Json;
using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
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
/// F-302 over MCP HTTP with a stubbed gateway and the real run/lock services on PostgreSQL:
/// gate I2, verification, container deletion, lock release and the legal walk to Closed.
/// </summary>
[Collection("postgres")]
public class ClosureToolsMcpTests : IAsyncLifetime
{
    private sealed class StubGateway : DataverseGatewayStubBase
    {
        public Guid TableId { get; } = Guid.NewGuid();

        public bool ReleaseHoldsComponents { get; set; }

        public List<string> Deleted { get; } = [];

        public override Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DataversePublisher>>(
                [new DataversePublisher(Guid.NewGuid(), "d365agenttest", "D365ConsultantAgent Test", "fft", false)]);

        public override Task<Guid> CreateSolutionAsync(DataverseSolutionSpec spec, CancellationToken ct = default) =>
            Task.FromResult(Guid.NewGuid());

        public override Task<IReadOnlyList<SolutionComponentInfo>> GetSolutionComponentsAsync(string solution, CancellationToken ct = default)
        {
            IReadOnlyList<SolutionComponentInfo> components = solution.StartsWith("FIX_")
                ? [new(TableId, 1, 0)]
                : ReleaseHoldsComponents ? [new(TableId, 1, 0)] : [];
            return Task.FromResult(components);
        }

        public override Task<byte[]> ExportSolutionAsync(string solution, CancellationToken ct = default) =>
            Task.FromResult(Encoding.UTF8.GetBytes("zip"));

        public override Task DeleteSolutionAsync(string solution, CancellationToken ct = default)
        {
            Deleted.Add(solution);
            return Task.CompletedTask;
        }
    }

    private const string Tenant = "mcp_closure";
    private const string Plan = """{"workItem":"WI-9900","close":"post-promotion"}""";

    private readonly PostgresContainerFixture _fixture;
    private readonly StubGateway _gateway = new();
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public ClosureToolsMcpTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);
        await using (var db = new ControlPlaneDbContext(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, Tenant)))
        {
            await new D365ConsultantAgent.ControlPlane.Repositories.ClientProfileRepository(db).UpsertAsync(new ClientProfile
            {
                Name = "Closure",
                DefaultPublisher = "d365agenttest",
                AllowedPublishersJson = """["d365agenttest"]""",
            });
        }

        _app = McpAppFactory.BuildHttpApp(
            [],
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
                ["D365ConsultantAgent:Artifacts:Root"] = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N")),
            },
            services => services.AddSingleton<IDataverseGateway>(_gateway));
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

    private static string Text(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().First().Text;

    [Fact]
    public async Task Closure_is_gated_refuses_incomplete_promotion_then_closes()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{_baseUrl}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { [TenantResolutionMiddleware.TenantHeaderName] = Tenant },
        });
        await using var client = await McpClient.CreateAsync(transport);

        var runId = JsonDocument.Parse(Text(await client.CallToolAsync("start_run", new Dictionary<string, object?>
        {
            ["workItemId"] = "WI-9900",
        }))).RootElement.GetProperty("runId").GetString()!;
        var planHash = PlanHash.Compute(Plan);

        await client.CallToolAsync("acquire_component_locks", new Dictionary<string, object?>
        {
            ["runId"] = runId,
            ["components"] = new object[] { new { componentType = "table", componentId = "fft_dossier" } },
        });

        // I2 gate first.
        var gated = await client.CallToolAsync("close_run_post_promotion", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["releaseSolution"] = "REL_Sales",
        });
        gated.IsError.Should().BeTrue("closure is a write tool behind the gate");

        await client.CallToolAsync("record_approval", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["gate"] = "g2", ["planJson"] = Plan, ["approvedBy"] = "lead@consultancy.example",
        });
        await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "closure_test",
        });

        // Promotion incomplete → refusal, container intact.
        _gateway.ReleaseHoldsComponents = false;
        var refused = await client.CallToolAsync("close_run_post_promotion", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["releaseSolution"] = "REL_Sales",
        });
        refused.IsError.Should().BeTrue();
        Text(refused).Should().Contain("missing from the release solution");
        _gateway.Deleted.Should().BeEmpty();

        // Promotion done → closure succeeds.
        _gateway.ReleaseHoldsComponents = true;
        var closed = await client.CallToolAsync("close_run_post_promotion", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["releaseSolution"] = "REL_Sales",
        });
        closed.IsError.Should().NotBe(true, because: Text(closed));
        var payload = JsonDocument.Parse(Text(closed)).RootElement;
        payload.GetProperty("fixDeleted").GetBoolean().Should().BeTrue();
        payload.GetProperty("locksReleased").GetInt32().Should().Be(1);
        payload.GetProperty("runState").GetString().Should().Be("Closed");
        _gateway.Deleted.Should().ContainSingle().Which.Should().StartWith("FIX_FFT_WI9900");

        // The run is terminal; the state survives in base.
        var state = JsonDocument.Parse(Text(await client.CallToolAsync("get_run_state", new Dictionary<string, object?>
        {
            ["runId"] = runId,
        }))).RootElement.GetProperty("state").GetString();
        state.Should().Be("Closed");

        // Journal (I5): refusal and success both traced.
        await using var db = new ControlPlaneDbContext(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, Tenant));
        var journal = await new D365ConsultantAgent.ControlPlane.Repositories.ActionLogStore(db).GetByRunAsync(Guid.Parse(runId));
        journal.Should().Contain(e => e.ToolName == "close_run_post_promotion" && e.Outcome == ActionOutcome.Refused);
        journal.Should().Contain(e => e.ToolName == "close_run_post_promotion" && e.Outcome == ActionOutcome.Success);
    }
}
