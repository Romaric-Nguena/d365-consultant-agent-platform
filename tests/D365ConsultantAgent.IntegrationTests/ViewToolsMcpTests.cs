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

/// <summary>F-104 over MCP HTTP with a stubbed gateway: gated view tools, actionable FetchXML refusals.</summary>
[Collection("postgres")]
public class ViewToolsMcpTests : IAsyncLifetime
{
    private sealed class StubGateway : DataverseGatewayStubBase
    {
        public DataverseViewSpec? CreatedView { get; private set; }

        public override Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DataversePublisher>>(
                [new DataversePublisher(Guid.NewGuid(), "acmepub", "Acme", "cts", false)]);

        public override Task<Guid> CreateSolutionAsync(DataverseSolutionSpec spec, CancellationToken cancellationToken = default) =>
            Task.FromResult(Guid.NewGuid());

        public override Task<DataverseTableInfo> GetTableInfoAsync(string tableLogicalName, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DataverseTableInfo(
                tableLogicalName, 10021, $"{tableLogicalName}id", [$"{tableLogicalName}id", "cts_name", "cts_delay"]));

        public override Task<Guid> CreateViewAsync(DataverseViewSpec spec, CancellationToken cancellationToken = default)
        {
            CreatedView = spec;
            return Task.FromResult(Guid.NewGuid());
        }

        public override Task AddSolutionComponentAsync(string s, int t, Guid c, bool a, bool d, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public override Task PublishTableAsync(string tableLogicalName, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private const string Tenant = "mcp_views";
    private const string Plan = """{"workItem":"WI-9500","steps":[{"op":"create_view"}]}""";

    private readonly PostgresContainerFixture _fixture;
    private readonly StubGateway _gateway = new();
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public ViewToolsMcpTests(PostgresContainerFixture fixture)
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
    public async Task Create_view_is_gated_validated_and_created()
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
            ["workItemId"] = "WI-9500",
        }))).RootElement.GetProperty("runId").GetString()!;
        await client.CallToolAsync("record_approval", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["gate"] = "g1", ["planJson"] = Plan, ["approvedBy"] = "consultant@consultancy.example",
        });
        await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "view_test",
        });

        // Gate check.
        var gated = await client.CallToolAsync("create_view", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = PlanHash.Compute("tampered"),
            ["table"] = "cts_invoice", ["name"] = "Overdue", ["columns"] = new[] { "cts_name" },
        });
        gated.IsError.Should().BeTrue("create_view must be behind the I2 gate");

        // Invalid FetchXML → actionable refusal (acceptance criterion).
        var refused = await client.CallToolAsync("create_view", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["table"] = "cts_invoice", ["name"] = "Bad", ["columns"] = new[] { "cts_name" },
            ["fetchXml"] = "<fetch><entity name='cts_invoice'><attribute name='cts_ghost'/></entity></fetch>",
        });
        refused.IsError.Should().BeTrue();
        Text(refused).Should().Contain("cts_ghost").And.Contain("does not exist");
        _gateway.CreatedView.Should().BeNull();

        // Nominal creation.
        var created = await client.CallToolAsync("create_view", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["table"] = "cts_invoice", ["name"] = "Overdue invoices", ["columns"] = new[] { "cts_name", "cts_delay" },
        });
        created.IsError.Should().NotBe(true, because: Text(created));
        _gateway.CreatedView!.LayoutXml.Should().Contain("object=\"10021\"");
    }
}
