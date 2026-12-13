using System.Text.Json;
using D365ConsultantAgent.ControlPlane;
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

/// <summary>F-202 over MCP HTTP: search and definition tools (store stubbed).</summary>
[Collection("postgres")]
public class KnowledgeSearchToolsMcpTests : IAsyncLifetime
{
    private sealed class StubStore : IKnowledgeStore
    {
        public Task<KnowledgeSnapshotInfo> ReplaceSnapshotAsync(IReadOnlyList<KnowledgeComponentRecord> c, IReadOnlyCollection<string>? scope = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<KnowledgeSnapshotInfo?> GetLatestSnapshotAsync(CancellationToken ct = default) =>
            Task.FromResult<KnowledgeSnapshotInfo?>(new(Guid.NewGuid(), DateTime.UtcNow, 2));

        public Task<IReadOnlyList<KnowledgeSearchHit>> SearchAsync(KnowledgeSearchQuery query, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<KnowledgeSearchHit>>(
                query.ComponentType == "view"
                    ? [new KnowledgeSearchHit("view", "Overdue invoices", "Overdue invoices", "cts_invoice")]
                    : []);

        public Task<string?> GetComponentDefinitionAsync(string type, string name, string? parent = null, CancellationToken ct = default) =>
            Task.FromResult<string?>(name == "cts_invoice" ? """{"logicalName":"cts_invoice"}""" : null);
    }

    private const string Tenant = "mcp_kn";

    private readonly PostgresContainerFixture _fixture;
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public KnowledgeSearchToolsMcpTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);

        _app = McpAppFactory.BuildHttpApp(
            [],
            new Dictionary<string, string?> { ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString },
            services => services.AddSingleton<IKnowledgeStore>(new StubStore()));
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
    public async Task Search_and_definition_tools_answer()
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

        var search = await client.CallToolAsync("search_metadata_index", new Dictionary<string, object?>
        {
            ["text"] = "cts_delay", ["componentType"] = "view",
        });
        search.IsError.Should().NotBe(true, because: Text(search));
        // #56 : la reponse porte desormais l'age de l'index A COTE des resultats. Les deux vont
        // ensemble — une liste vide sur un index perime ne prouve rien, et le taire a produit une
        // cartographie fausse le 30/07.
        var reponse = JsonDocument.Parse(Text(search)).RootElement;
        reponse.GetProperty("hits")[0].GetProperty("name").GetString().Should().Be("Overdue invoices");
        reponse.GetProperty("index").GetProperty("status").GetString()
            .Should().BeOneOf("fresh", "stale", "never");

        var definition = await client.CallToolAsync("get_component_definition", new Dictionary<string, object?>
        {
            ["componentType"] = "table", ["name"] = "cts_invoice",
        });
        definition.IsError.Should().NotBe(true, because: Text(definition));
        Text(definition).Should().Contain("cts_invoice");

        var missing = await client.CallToolAsync("get_component_definition", new Dictionary<string, object?>
        {
            ["componentType"] = "table", ["name"] = "ghost",
        });
        missing.IsError.Should().BeTrue();
        Text(missing).Should().Contain("run_metadata_snapshot");
    }
}
