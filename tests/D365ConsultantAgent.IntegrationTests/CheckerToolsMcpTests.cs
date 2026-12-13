using System.Text.Json;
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
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>F-107 over MCP HTTP: gated checker tool returning the structured verdict (service stubbed).</summary>
[Collection("postgres")]
public class CheckerToolsMcpTests : IAsyncLifetime
{
    private sealed class StubChecker : ISolutionCheckerService
    {
        public Task<SolutionCheckResult> RunCheckAsync(Guid runId, CancellationToken ct = default) =>
            Task.FromResult(new SolutionCheckResult(
                "FIX_CTS_WI9800_check",
                SolutionCheckResult.VerdictBlocked,
                true,
                new Dictionary<string, int> { ["High"] = 2, ["Medium"] = 1 },
                [new SolutionCheckIssue("web-use-async", "High", "Sync XHR detected")],
                "t/WI-9800/report.sarif.json"));
    }

    private sealed class StubGateway : DataverseGatewayStubBase
    {
        public override Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DataversePublisher>>(
                [new DataversePublisher(Guid.NewGuid(), "acmepub", "Acme", "cts", false)]);

        public override Task<Guid> CreateSolutionAsync(DataverseSolutionSpec spec, CancellationToken ct = default) =>
            Task.FromResult(Guid.NewGuid());
    }

    private const string Tenant = "mcp_check";
    private const string Plan = """{"workItem":"WI-9800","steps":[{"op":"run_solution_checker"}]}""";

    private readonly PostgresContainerFixture _fixture;
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public CheckerToolsMcpTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);
        await using (var db = new ControlPlaneDbContext(
            ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, Tenant)))
        {
            await new ClientProfileRepository(db).UpsertAsync(new ClientProfile
            {
                Name = "ACME",
                DefaultPublisher = "acmepub",
                AllowedPublishersJson = """["acmepub"]""",
            });
        }

        _app = McpAppFactory.BuildHttpApp(
            [],
            new Dictionary<string, string?> { ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString },
            services =>
            {
                services.AddSingleton<IDataverseGateway>(new StubGateway());
                services.AddSingleton<ISolutionCheckerService>(new StubChecker());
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

    private static string Text(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().First().Text;

    [Fact]
    public async Task Checker_tool_is_gated_and_returns_the_structured_verdict()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{_baseUrl}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string>
            {
                [TenantResolutionMiddleware.TenantHeaderName] = Tenant,
            },
        });
        await using var client = await McpClient.CreateAsync(transport);
        var planHash = PlanHash.Compute(Plan);

        var runId = JsonDocument.Parse(Text(await client.CallToolAsync("start_run", new Dictionary<string, object?>
        {
            ["workItemId"] = "WI-9800",
        }))).RootElement.GetProperty("runId").GetString()!;

        // Gate: no approval yet.
        var gated = await client.CallToolAsync("run_solution_checker", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
        });
        gated.IsError.Should().BeTrue("run_solution_checker must be behind the I2 gate");

        await client.CallToolAsync("record_approval", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["gate"] = "g1", ["planJson"] = Plan, ["approvedBy"] = "consultant@consultancy.example",
        });

        var result = await client.CallToolAsync("run_solution_checker", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
        });
        result.IsError.Should().NotBe(true, because: Text(result));
        var payload = JsonDocument.Parse(Text(result)).RootElement;
        payload.GetProperty("verdict").GetString().Should().Be("blocked");
        payload.GetProperty("blocking").GetBoolean().Should().BeTrue();
        payload.GetProperty("issueCountsBySeverity").GetProperty("High").GetInt32().Should().Be(2);
        payload.GetProperty("reportArtifactRef").GetString().Should().NotBeNullOrWhiteSpace();
    }
}
