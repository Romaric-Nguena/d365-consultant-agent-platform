using System.Diagnostics;
using System.Text;
using System.Text.Json;
using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.ControlPlane.Repositories;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Jobs;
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
/// F-106 over MCP HTTP: automatic before-snapshot on the first component write, unpack_to_git
/// (after), scoped publish — with a stubbed gateway/unpacker and a real temp git repo.
/// </summary>
[Collection("postgres")]
public class SnapshotToolsMcpTests : IAsyncLifetime
{
    private sealed class StubGateway : DataverseGatewayStubBase
    {
        public Guid EntityId { get; } = Guid.NewGuid();

        public override Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DataversePublisher>>(
                [new DataversePublisher(Guid.NewGuid(), "acmepub", "Acme", "cts", false)]);

        public override Task<Guid> CreateSolutionAsync(DataverseSolutionSpec spec, CancellationToken ct = default) =>
            Task.FromResult(Guid.NewGuid());

        public override Task<DataversePublisher> GetSolutionPublisherAsync(string s, CancellationToken ct = default) =>
            Task.FromResult(new DataversePublisher(Guid.NewGuid(), "acmepub", "Acme", "cts", false));

        public override Task<DataverseTableCreation> CreateTableAsync(DataverseTableSpec spec, CancellationToken ct = default) =>
            Task.FromResult(new DataverseTableCreation(EntityId, Guid.NewGuid(), spec.SchemaName.ToLowerInvariant()));

        public override Task<Guid> CreateColumnAsync(DataverseColumnSpec spec, CancellationToken ct = default) =>
            Task.FromResult(Guid.NewGuid());

        public override Task AddSolutionComponentAsync(string s, int t, Guid c, bool a, bool d, CancellationToken ct = default) =>
            Task.CompletedTask;

        public override Task<byte[]> ExportSolutionAsync(string solutionUniqueName, CancellationToken ct = default) =>
            Task.FromResult(Encoding.UTF8.GetBytes($"zip:{solutionUniqueName}:{DateTime.UtcNow.Ticks}"));

        public override Task<IReadOnlyList<SolutionComponentInfo>> GetSolutionComponentsAsync(string s, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<SolutionComponentInfo>>([new SolutionComponentInfo(EntityId, 1, 1)]);

        public override Task<string> GetTableLogicalNameByMetadataIdAsync(Guid m, CancellationToken ct = default) =>
            Task.FromResult("cts_invoice");

        public override Task PublishTableAsync(string tableLogicalName, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeUnpacker : ISolutionUnpacker
    {
        public async Task UnpackAsync(string zipPath, string outputDirectory, CancellationToken ct = default)
        {
            var content = await File.ReadAllBytesAsync(zipPath, ct);
            await File.WriteAllTextAsync(
                Path.Combine(outputDirectory, "solution.xml"), Encoding.UTF8.GetString(content), ct);
        }
    }

    private const string Tenant = "mcp_snap";
    private const string Plan = """{"workItem":"WI-9700","steps":[{"op":"create_table"}]}""";

    private readonly PostgresContainerFixture _fixture;
    private readonly StubGateway _gateway = new();
    private readonly string _repoPath = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N"));
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public SnapshotToolsMcpTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_repoPath);
        RunGit(_repoPath, "init");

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
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
                ["D365ConsultantAgent:Snapshots:RepoPath"] = _repoPath,
            },
            services =>
            {
                services.AddSingleton<IDataverseGateway>(_gateway);
                services.AddSingleton<ISolutionUnpacker>(new FakeUnpacker());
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
            Directory.Delete(_repoPath, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static void RunGit(string repoPath, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = repoPath, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        p.WaitForExit();
    }

    private string GitLog()
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _repoPath, RedirectStandardOutput = true };
        psi.ArgumentList.Add("log");
        psi.ArgumentList.Add("--oneline");
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return output;
    }

    private static string Text(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().First().Text;

    [Fact]
    public async Task Auto_before_then_after_snapshot_and_scoped_publish()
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
            ["workItemId"] = "WI-9700",
        }))).RootElement.GetProperty("runId").GetString()!;
        await client.CallToolAsync("record_approval", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["gate"] = "g1", ["planJson"] = Plan, ["approvedBy"] = "consultant@consultancy.example",
        });
        await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "snap_test",
        });

        // First component write → automatic before snapshot (cadrage §8.1).
        var created = await client.CallToolAsync("create_table", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["schemaName"] = "cts_invoice", ["displayName"] = "Invoice",
        });
        created.IsError.Should().NotBe(true, because: Text(created));
        File.Exists(Path.Combine(_repoPath, "tickets", "WI9700", "before", "solution.xml"))
            .Should().BeTrue("the first component write must trigger the before snapshot");

        // Second component write → no second before snapshot.
        await client.CallToolAsync("create_column", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["table"] = "cts_invoice", ["schemaName"] = "cts_delayint", ["displayName"] = "Delay", ["type"] = "integer",
        });
        GitLog().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Count(l => l.Contains("before")).Should().Be(1, "the before snapshot is taken once per run");

        // Gate check on the snapshot tools.
        var gated = await client.CallToolAsync("unpack_to_git", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = PlanHash.Compute("tampered"),
        });
        gated.IsError.Should().BeTrue("unpack_to_git must be behind the I2 gate");

        // After snapshot.
        var after = await client.CallToolAsync("unpack_to_git", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["label"] = "after",
        });
        after.IsError.Should().NotBe(true, because: Text(after));
        var payload = JsonDocument.Parse(Text(after)).RootElement;
        payload.GetProperty("repoRelativePath").GetString().Should().Be("tickets/WI9700/after");
        payload.GetProperty("changed").GetBoolean().Should().BeTrue();
        File.Exists(Path.Combine(_repoPath, "tickets", "WI9700", "after", "solution.xml")).Should().BeTrue();

        // Export alone + scoped publish.
        var export = await client.CallToolAsync("export_solution", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
        });
        export.IsError.Should().NotBe(true, because: Text(export));

        var publish = await client.CallToolAsync("publish_customizations", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
        });
        publish.IsError.Should().NotBe(true, because: Text(publish));
        JsonDocument.Parse(Text(publish)).RootElement.GetProperty("publishedTables")[0].GetString()
            .Should().Be("cts_invoice");
    }
}
