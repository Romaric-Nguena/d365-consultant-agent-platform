using System.Diagnostics;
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

/// <summary>F-203 over MCP HTTP: index_code_repos and search_code_index end to end (real git + real store).</summary>
[Collection("postgres")]
public class CodeIndexToolsMcpTests : IAsyncLifetime
{
    private const string Tenant = "mcp_code";

    private readonly PostgresContainerFixture _fixture;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N"));
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public CodeIndexToolsMcpTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);

        var repo = Path.Combine(_root, "repo");
        Directory.CreateDirectory(repo);
        File.WriteAllText(Path.Combine(repo, "TripDeletePlugin.cs"), """
            namespace Acme.Plugins
            {
                public class TripDeletePlugin : IPlugin
                {
                    public void Execute(IServiceProvider sp)
                    {
                        if (context.PrimaryEntityName != "contoso_trip") return;
                    }
                }
            }
            """);
        RunGit(repo, "init");
        RunGit(repo, "add", "-A");
        RunGit(repo, "-c", "user.name=T", "-c", "user.email=t@t", "commit", "-m", "init");

        _app = McpAppFactory.BuildHttpApp(
            [],
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
                ["D365ConsultantAgent:CodeIndex:Repos:0"] = repo,
                ["D365ConsultantAgent:CodeIndex:WorkRoot"] = Path.Combine(_root, "cache"),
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

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static void RunGit(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        p.WaitForExit();
    }

    private static string Text(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().First().Text;

    [Fact]
    public async Task Index_then_search_through_mcp()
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

        var indexed = await client.CallToolAsync("index_code_repos");
        indexed.IsError.Should().NotBe(true, because: Text(indexed));
        JsonDocument.Parse(Text(indexed)).RootElement.GetProperty("classCount").GetInt32().Should().Be(1);

        var search = await client.CallToolAsync("search_code_index", new Dictionary<string, object?>
        {
            ["text"] = "contoso_trip",
        });
        search.IsError.Should().NotBe(true, because: Text(search));
        // #94 : la reponse porte desormais l'ETAT de l'index a cote des resultats — une liste vide
        // ne doit plus pouvoir se lire comme « ce code n'existe pas ».
        var reponse = JsonDocument.Parse(Text(search)).RootElement;
        reponse.GetProperty("indexIsEmpty").GetBoolean().Should().BeFalse();

        var hit = reponse.GetProperty("hits")[0];
        hit.GetProperty("className").GetString().Should().Be("TripDeletePlugin");
        hit.GetProperty("file").GetString().Should().EndWith("TripDeletePlugin.cs");
        hit.GetProperty("excerpt").GetString().Should().Contain("class TripDeletePlugin");
    }
}
