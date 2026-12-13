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

/// <summary>F-105 over MCP HTTP with a stubbed gateway: gated upsert/publish, blocking naming warning.</summary>
[Collection("postgres")]
public class WebResourceToolsMcpTests : IAsyncLifetime
{
    private sealed class StubGateway : DataverseGatewayStubBase
    {
        public DataverseWebResourceSpec? Upserted { get; private set; }

        public Guid? Published { get; private set; }

        public Guid WebResourceId { get; } = Guid.NewGuid();

        public override Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DataversePublisher>>(
                [new DataversePublisher(Guid.NewGuid(), "acmepub", "Acme", "cts", false)]);

        public override Task<Guid> CreateSolutionAsync(DataverseSolutionSpec spec, CancellationToken cancellationToken = default) =>
            Task.FromResult(Guid.NewGuid());

        public override Task<DataversePublisher> GetSolutionPublisherAsync(string solutionUniqueName, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DataversePublisher(Guid.NewGuid(), "acmepub", "Acme", "cts", false));

        public override Task<DataverseWebResourceInfo?> GetWebResourceAsync(string name, bool includeContent = false, CancellationToken cancellationToken = default) =>
            Task.FromResult(Upserted is not null && Upserted.Name == name
                ? new DataverseWebResourceInfo(WebResourceId, name, false)
                : null);

        public override Task<DataverseWebResourceUpsert> UpsertWebResourceAsync(DataverseWebResourceSpec spec, CancellationToken cancellationToken = default)
        {
            Upserted = spec;
            return Task.FromResult(new DataverseWebResourceUpsert(WebResourceId, true));
        }

        public override Task PublishWebResourceAsync(Guid webResourceId, CancellationToken cancellationToken = default)
        {
            Published = webResourceId;
            return Task.CompletedTask;
        }

        public override Task AddSolutionComponentAsync(string s, int t, Guid c, bool a, bool d, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private const string Tenant = "mcp_wr";
    private const string Plan = """{"workItem":"WI-9600","steps":[{"op":"upsert_webresource"}]}""";

    private readonly PostgresContainerFixture _fixture;
    private readonly StubGateway _gateway = new();
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public WebResourceToolsMcpTests(PostgresContainerFixture fixture)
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
                NamingConventionsJson = """{"webResourceNameRegex":"^cts_/js/[a-z_]+\\.js$"}""",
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
    public async Task Upsert_and_publish_through_mcp_with_blocking_naming()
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
            ["workItemId"] = "WI-9600",
        }))).RootElement.GetProperty("runId").GetString()!;
        await client.CallToolAsync("record_approval", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["gate"] = "g1", ["planJson"] = Plan, ["approvedBy"] = "consultant@consultancy.example",
        });
        await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "wr_test",
        });

        // Naming convention from the client profile → blocking warning.
        var refused = await client.CallToolAsync("upsert_webresource", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["name"] = "cts_random.js", ["javascript"] = "x();",
        });
        refused.IsError.Should().BeTrue();
        Text(refused).Should().Contain("naming convention");
        _gateway.Upserted.Should().BeNull();

        // F-204c: unsupported JS pattern → blocking lint through MCP, nothing written.
        var linted = await client.CallToolAsync("upsert_webresource", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["name"] = "cts_/js/invoice_form.js", ["javascript"] = "Xrm.Page.getAttribute('name');",
        });
        linted.IsError.Should().BeTrue("Xrm.Page is deprecated (lint F-204c)");
        Text(linted).Should().Contain("Xrm.Page").And.Contain("line 1");
        _gateway.Upserted.Should().BeNull();

        // Conforming name → upsert then publish.
        var upserted = await client.CallToolAsync("upsert_webresource", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["name"] = "cts_/js/invoice_form.js", ["javascript"] = "console.log('hello');",
        });
        upserted.IsError.Should().NotBe(true, because: Text(upserted));
        JsonDocument.Parse(Text(upserted)).RootElement.GetProperty("created").GetBoolean().Should().BeTrue();

        var published = await client.CallToolAsync("publish_webresource", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["name"] = "cts_/js/invoice_form.js",
        });
        published.IsError.Should().NotBe(true, because: Text(published));
        _gateway.Published.Should().Be(_gateway.WebResourceId);
    }
}
