using System.ComponentModel;
using System.Text.Json;
using D365ConsultantAgent.ControlPlane;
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
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// A write tool with deliberately NO gate code inside: the central tools/call filter
/// (invariant I2) is the only thing standing between the call and the write.
/// </summary>
[McpServerToolType]
public sealed class FakeWriteTools
{
    [McpServerTool(Name = "fake_write_component")]
    [Description("Test-only write tool.")]
    public static string FakeWrite(string runId, string planHash, string payload = "noop") => $"written:{payload}";
}

/// <summary>
/// F-006 acceptance criterion 1 over MCP HTTP: write tool without approval → explicit refusal;
/// with a tampered plan hash → refusal; with the approved hash → passes. The enforcement is the
/// central AddCallToolFilter middleware, not the tool.
/// </summary>
[Collection("postgres")]
public class ApprovalGateMcpTests : IAsyncLifetime
{
    private const string Tenant = "mcp_gate";
    private const string Plan = """{"workItem":"WI-9100","steps":[{"op":"create_column","column":"cts_delay"}]}""";

    private readonly PostgresContainerFixture _fixture;
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public ApprovalGateMcpTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);

        _app = McpAppFactory.BuildHttpApp(
            [],
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
                ["D365ConsultantAgent:WriteTools:0"] = "fake_write_component",
            },
            services => services.AddMcpServer().WithTools<FakeWriteTools>());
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

    private async Task<McpClient> CreateClientAsync()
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
        return await McpClient.CreateAsync(transport);
    }

    private static string ResultText(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().First().Text;

    [Fact]
    public async Task Write_tool_is_gated_by_the_central_filter()
    {
        await using var client = await CreateClientAsync();

        // Arrange: a run.
        var startResult = await client.CallToolAsync("start_run", new Dictionary<string, object?>
        {
            ["workItemId"] = "WI-9100",
        });
        var runId = JsonDocument.Parse(ResultText(startResult)).RootElement.GetProperty("runId").GetString()!;
        var planHash = PlanHash.Compute(Plan);

        // 1. Without approval → explicit refusal.
        var refused = await client.CallToolAsync("fake_write_component", new Dictionary<string, object?>
        {
            ["runId"] = runId,
            ["planHash"] = planHash,
        });
        refused.IsError.Should().BeTrue("a write without approval must be refused");
        ResultText(refused).Should().Contain("refused").And.Contain("I2");

        // Record the approval through MCP.
        var approval = await client.CallToolAsync("record_approval", new Dictionary<string, object?>
        {
            ["runId"] = runId,
            ["gate"] = "g1",
            ["planJson"] = Plan,
            ["approvedBy"] = "consultant@consultancy.example",
        });
        approval.IsError.Should().NotBe(true);

        // 2. Tampered plan (different hash) → refusal.
        var tampered = await client.CallToolAsync("fake_write_component", new Dictionary<string, object?>
        {
            ["runId"] = runId,
            ["planHash"] = PlanHash.Compute(Plan.Replace("cts_delay", "cts_backdoor")),
        });
        tampered.IsError.Should().BeTrue("a modified plan must invalidate the approval");
        ResultText(tampered).Should().Contain("modified");

        // 3. Approved hash → the tool executes.
        var allowed = await client.CallToolAsync("fake_write_component", new Dictionary<string, object?>
        {
            ["runId"] = runId,
            ["planHash"] = planHash,
            ["payload"] = "col:cts_delay",
        });
        allowed.IsError.Should().NotBe(true);
        ResultText(allowed).Should().Contain("written:col:cts_delay");

        // verify_approval agrees, in code.
        var verified = await client.CallToolAsync("verify_approval", new Dictionary<string, object?>
        {
            ["runId"] = runId,
            ["planJson"] = Plan,
        });
        JsonDocument.Parse(ResultText(verified)).RootElement.GetProperty("approved").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Write_tool_without_plan_hash_argument_is_refused()
    {
        await using var client = await CreateClientAsync();

        var result = await client.CallToolAsync("fake_write_component", new Dictionary<string, object?>
        {
            ["runId"] = Guid.NewGuid().ToString(),
        });

        result.IsError.Should().BeTrue();
        ResultText(result).Should().Contain("planHash");
    }
}
