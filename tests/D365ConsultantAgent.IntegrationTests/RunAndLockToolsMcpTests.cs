using System.Text.Json;
using D365ConsultantAgent.ControlPlane;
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

/// <summary>F-005: the four run/lock tools through the MCP HTTP transport (CONVENTIONS §Tests).</summary>
[Collection("postgres")]
public class RunAndLockToolsMcpTests : IAsyncLifetime
{
    private const string Tenant = "mcp_locks";

    private readonly PostgresContainerFixture _fixture;
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public RunAndLockToolsMcpTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);

        _app = McpAppFactory.BuildHttpApp([], new Dictionary<string, string?>
        {
            ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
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

    private static JsonElement ToolJson(CallToolResult result)
    {
        result.IsError.Should().NotBe(true);
        var text = result.Content.OfType<TextContentBlock>().First().Text;
        return JsonDocument.Parse(text).RootElement;
    }

    [Fact]
    public async Task Full_run_and_lock_scenario_through_mcp()
    {
        await using var client = await CreateClientAsync();

        // start_run
        var started = ToolJson(await client.CallToolAsync("start_run", new Dictionary<string, object?>
        {
            ["workItemId"] = "WI-7001",
            ["runType"] = "evolution",
            ["summary"] = "Add overdue reminder delay",
        }));
        started.GetProperty("state").GetString().Should().Be("Analysis");
        var runId = started.GetProperty("runId").GetString()!;

        // get_run_state
        var state = ToolJson(await client.CallToolAsync("get_run_state", new Dictionary<string, object?>
        {
            ["runId"] = runId,
        }));
        state.GetProperty("workItemId").GetString().Should().Be("WI-7001");

        // acquire_component_locks — run 1 succeeds
        var acquired = ToolJson(await client.CallToolAsync("acquire_component_locks", new Dictionary<string, object?>
        {
            ["runId"] = runId,
            ["components"] = new[] { new { componentType = "column", componentId = "cts_invoice.cts_delay" } },
        }));
        acquired.GetProperty("acquired").GetBoolean().Should().BeTrue();

        // second run on another ticket collides and learns who holds the lock
        var otherRunId = ToolJson(await client.CallToolAsync("start_run", new Dictionary<string, object?>
        {
            ["workItemId"] = "WI-7002",
        })).GetProperty("runId").GetString()!;

        var conflict = ToolJson(await client.CallToolAsync("acquire_component_locks", new Dictionary<string, object?>
        {
            ["runId"] = otherRunId,
            ["components"] = new[] { new { componentType = "column", componentId = "cts_invoice.cts_delay" } },
        }));
        conflict.GetProperty("acquired").GetBoolean().Should().BeFalse();
        var conflictEntry = conflict.GetProperty("conflicts")[0];
        conflictEntry.GetProperty("holderRunId").GetString().Should().Be(runId);
        conflictEntry.GetProperty("holderWorkItemId").GetString().Should().Be("WI-7001");

        // release_locks
        var released = ToolJson(await client.CallToolAsync("release_locks", new Dictionary<string, object?>
        {
            ["runId"] = runId,
        }));
        released.GetProperty("released").GetInt32().Should().Be(1);
    }

    [Fact]
    public async Task Duplicate_start_run_yields_a_clean_mcp_error()
    {
        await using var client = await CreateClientAsync();

        ToolJson(await client.CallToolAsync("start_run", new Dictionary<string, object?>
        {
            ["workItemId"] = "WI-7100",
        }));

        var result = await client.CallToolAsync("start_run", new Dictionary<string, object?>
        {
            ["workItemId"] = "WI-7100",
        });

        result.IsError.Should().BeTrue("a duplicate active run must be refused cleanly");
        result.Content.OfType<TextContentBlock>().First().Text.Should().Contain("WI-7100");
    }
}
