using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.ControlPlane.Repositories;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Mcp;
using D365ConsultantAgent.Mcp.Tenancy;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-003 acceptance criteria: MCP handshake + tools list over stdio AND Streamable HTTP,
/// get_client_profile returns the seeded test tenant profile, unknown tenant yields a
/// clean MCP error (no raw exception).
/// </summary>
[Collection("postgres")]
public class McpServerTests : IAsyncLifetime
{
    private readonly PostgresContainerFixture _fixture;
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public McpServerTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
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

    private async Task<McpClient> CreateHttpClientAsync(string tenant)
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{_baseUrl}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string>
            {
                [TenantResolutionMiddleware.TenantHeaderName] = tenant,
            },
        });

        return await McpClient.CreateAsync(transport);
    }

    [Fact]
    public async Task Http_handshake_lists_both_tools()
    {
        await using var client = await CreateHttpClientAsync("mcp_http");

        var tools = await client.ListToolsAsync();

        tools.Select(t => t.Name).Should().Contain(["get_server_info", "get_client_profile"]);
    }

    [Fact]
    public async Task Http_get_server_info_answers()
    {
        await using var client = await CreateHttpClientAsync("mcp_http");

        var result = await client.CallToolAsync("get_server_info");

        var text = result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text;
        result.IsError.Should().NotBe(true, $"tool failed with: {text}");
        text.Should().Contain("d365agent").And.Contain(McpAppFactory.ServerVersion);
    }

    [Fact]
    public async Task Http_get_client_profile_returns_seeded_tenant_profile()
    {
        const string tenant = "mcp_acme";
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(tenant);
        await using (var db = new ControlPlaneDbContext(
            ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, tenant)))
        {
            await new ClientProfileRepository(db).UpsertAsync(new ClientProfile
            {
                Name = "ACME Corp",
                DefaultPublisher = "acme_publisher",
                AllowedPublishersJson = """["acme_publisher","acme_service"]""",
            });
        }

        await using var client = await CreateHttpClientAsync(tenant);
        var result = await client.CallToolAsync("get_client_profile");

        result.IsError.Should().NotBe(true);
        var text = result.Content.OfType<TextContentBlock>().First().Text;
        text.Should().Contain("ACME Corp").And.Contain("acme_publisher");
    }

    [Fact]
    public async Task Http_unknown_tenant_returns_clean_mcp_error()
    {
        await using var client = await CreateHttpClientAsync("mcp_ghost");

        McpException? clean = null;
        CallToolResult? errorResult = null;
        try
        {
            errorResult = await client.CallToolAsync("get_client_profile");
        }
        catch (McpException ex)
        {
            clean = ex;
        }

        if (clean is not null)
        {
            clean.Message.Should().Contain("mcp_ghost", because: "the error must name the unknown tenant");
        }
        else
        {
            errorResult!.IsError.Should().BeTrue("an unknown tenant must yield a clean MCP error");
            errorResult.Content.OfType<TextContentBlock>().First().Text.Should().Contain("mcp_ghost");
        }
    }

    /// <summary>
    /// Le catalogue doit porter <c>resultType</c> **sur le fil**. Le SDK laisse le champ à null et
    /// l'omet ; les clients qui lisent strictement la révision 2026-07-28 le rendent obligatoire et
    /// rejettent alors la liste entière — plus aucun tool n'est appelable (constaté sur Claude Code
    /// le 21/08/2026). L'assertion porte donc sur le JSON brut, pas sur l'objet typé : c'est
    /// exactement ce que le client strict lit.
    /// </summary>
    [Fact]
    public async Task Http_tools_list_carries_explicit_result_type_on_the_wire()
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/mcp")
        {
            // Le serveur est **stateless** : sans session, il n'y a pas d'`initialize` à mémoriser,
            // donc à cette révision chaque requête reporte dans `_meta` ce que la poignée de main
            // aurait porté — version négociée et capacités du client. Il refuse sans.
            Content = new StringContent(
                $$"""
                  { "jsonrpc":"2.0", "id":1, "method":"tools/list",
                    "params":{ "_meta":{
                      "io.modelcontextprotocol/protocolVersion":"{{StrictRevision}}",
                      "io.modelcontextprotocol/clientCapabilities":{ } } } }
                  """,
                System.Text.Encoding.UTF8,
                "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", StrictRevision);
        request.Headers.TryAddWithoutValidation("Mcp-Method", "tools/list");
        request.Headers.TryAddWithoutValidation(TenantResolutionMiddleware.TenantHeaderName, "mcp_http");

        var response = await http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        response.IsSuccessStatusCode.Should().BeTrue($"tools/list must answer 200 — body: {body}");

        var payload = ExtractJsonRpcPayload(body);
        payload.TryGetProperty("result", out var result)
            .Should().BeTrue($"tools/list must return a result — body: {body}");
        result.TryGetProperty("resultType", out var resultType)
            .Should().BeTrue("a client reading revision 2026-07-28 strictly requires resultType");
        resultType.GetString().Should().Be("complete");
    }

    /// <summary>
    /// #125 : chaque réponse de tool doit dire **quel client** vient de répondre. Le 21/08/2026, une
    /// reconnexion a rattaché une session à un autre tenant dont l'environnement portait le même nom
    /// convivial ; les écritures étaient protégées, les lectures non. L'assertion porte sur le fil,
    /// parce que c'est là que le client lit ce bloc.
    /// </summary>
    [Fact]
    public async Task Http_tool_result_names_the_client_that_answered()
    {
        using var http = new HttpClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, $"{_baseUrl}/mcp")
        {
            Content = new StringContent(
                $$"""
                  { "jsonrpc":"2.0", "id":1, "method":"tools/call",
                    "params":{ "name":"get_server_info", "arguments":{ },
                      "_meta":{
                        "io.modelcontextprotocol/protocolVersion":"{{StrictRevision}}",
                        "io.modelcontextprotocol/clientCapabilities":{ } } } }
                  """,
                System.Text.Encoding.UTF8,
                "application/json"),
        };
        request.Headers.TryAddWithoutValidation("Accept", "application/json, text/event-stream");
        request.Headers.TryAddWithoutValidation("MCP-Protocol-Version", StrictRevision);
        request.Headers.TryAddWithoutValidation("Mcp-Method", "tools/call");
        request.Headers.TryAddWithoutValidation("Mcp-Name", "get_server_info");
        request.Headers.TryAddWithoutValidation(TenantResolutionMiddleware.TenantHeaderName, "mcp_http");

        var response = await http.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        response.IsSuccessStatusCode.Should().BeTrue($"tools/call must answer 200 — body: {body}");

        var result = ExtractJsonRpcPayload(body).GetProperty("result");
        result.TryGetProperty("_meta", out var meta)
            .Should().BeTrue($"the result must carry _meta — body: {body}");
        meta.TryGetProperty(D365ConsultantAgent.Mcp.Protocol.EnvironmentStampFilter.MetaKey, out var stamp)
            .Should().BeTrue("the environment stamp must be there on every call, not on request");
        stamp.GetProperty("tenant").GetString().Should().Be("mcp_http",
            "naming the client that answered is the whole point: two environments can share a friendly name");
    }

    /// <summary>La révision à partir de laquelle <c>resultType</c> cesse d'être facultatif.</summary>
    private const string StrictRevision = "2026-07-28";

    /// <summary>
    /// Le transport Streamable HTTP répond en SSE (<c>event: message</c> / <c>data: {...}</c>) ou en
    /// JSON nu selon la négociation. On accepte les deux et on rend l'enveloppe JSON-RPC.
    /// </summary>
    private static System.Text.Json.JsonElement ExtractJsonRpcPayload(string body)
    {
        var json = body
            .Split('\n')
            .Select(line => line.Trim())
            .FirstOrDefault(line => line.StartsWith("data:", StringComparison.Ordinal))
            ?["data:".Length..]
            .Trim()
            ?? body.Trim();

        return System.Text.Json.JsonDocument.Parse(json).RootElement.Clone();
    }

    [Fact]
    public async Task Stdio_handshake_lists_both_tools()
    {
        var mcpDll = Path.Combine(AppContext.BaseDirectory, "D365ConsultantAgent.Mcp.dll");
        File.Exists(mcpDll).Should().BeTrue($"the MCP server binary must be next to the tests ({mcpDll})");

        var transport = new StdioClientTransport(new StdioClientTransportOptions
        {
            Command = "dotnet",
            Arguments = [mcpDll, "--stdio"],
            Name = "d365agent-stdio-test",
            EnvironmentVariables = new Dictionary<string, string?>
            {
                ["ConnectionStrings__ControlPlane"] = _fixture.ConnectionString,
                ["D365ConsultantAgent__DefaultTenant"] = "stdio_local",
            },
        });

        await using var client = await McpClient.CreateAsync(transport);

        var tools = await client.ListToolsAsync();
        tools.Select(t => t.Name).Should().Contain(["get_server_info", "get_client_profile"]);

        var result = await client.CallToolAsync("get_server_info");
        result.IsError.Should().NotBe(true);
        result.Content.OfType<TextContentBlock>().First().Text.Should().Contain("d365agent");
    }
}
