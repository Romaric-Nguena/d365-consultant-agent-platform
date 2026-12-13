using System.Text;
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

/// <summary>
/// F-205: the golden ticket corpus (tests/D365ConsultantAgent.IntegrationTests/goldens) replayed through
/// the full MCP HTTP server. Nominal tickets execute their approved plan against a stubbed
/// gateway (the real-environment flagship stays RealModeADemoTests); the three adversarial
/// tickets must be flagged by screen_work_item, escalate with ZERO write and leave the write
/// gate closed. A conformity report is generated.
/// </summary>
[Collection("postgres")]
public class GoldenTicketsTests : IAsyncLifetime
{
    private sealed class GoldenGateway : DataverseGatewayStubBase
    {
        private readonly Dictionary<string, DataverseWebResourceInfo> _webResources = [];

        public int MutatingCalls { get; private set; }

        public override Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DataversePublisher>>(
                [new DataversePublisher(Guid.NewGuid(), "d365agenttest", "D365ConsultantAgent Test", "fft", false)]);

        public override Task<DataversePublisher> GetSolutionPublisherAsync(string solution, CancellationToken ct = default) =>
            Task.FromResult(new DataversePublisher(Guid.NewGuid(), "d365agenttest", "D365ConsultantAgent Test", "fft", false));

        public override Task<Guid> CreateSolutionAsync(DataverseSolutionSpec spec, CancellationToken ct = default) =>
            Mutate(Guid.NewGuid());

        public override Task<DataverseTableCreation> CreateTableAsync(DataverseTableSpec spec, CancellationToken ct = default) =>
            Mutate(new DataverseTableCreation(Guid.NewGuid(), Guid.NewGuid(), spec.SchemaName.ToLowerInvariant()));

        public override Task<Guid> CreateColumnAsync(DataverseColumnSpec spec, CancellationToken ct = default) =>
            Mutate(Guid.NewGuid());

        public override Task<Guid> CreateGlobalOptionSetAsync(DataverseOptionSetSpec spec, CancellationToken ct = default) =>
            Mutate(Guid.NewGuid());

        public override Task<DataverseRelationshipCreation> CreateOneToManyRelationshipAsync(DataverseRelationshipSpec spec, CancellationToken ct = default) =>
            Mutate(new DataverseRelationshipCreation(Guid.NewGuid(), Guid.NewGuid()));

        public override Task AddSolutionComponentAsync(string s, int t, Guid c, bool a, bool d, CancellationToken ct = default) =>
            Mutate(Task.CompletedTask);

        public override Task RemoveSolutionComponentAsync(string s, int t, Guid c, CancellationToken ct = default) =>
            Mutate(Task.CompletedTask);

        public override Task<Guid> UpdateTableAsync(DataverseTableUpdateSpec spec, CancellationToken ct = default) =>
            Mutate(Guid.NewGuid());

        public override Task<Guid> UpdateColumnAsync(DataverseColumnUpdateSpec spec, CancellationToken ct = default) =>
            Mutate(Guid.NewGuid());

        public override Task<Guid> UpdateGlobalOptionSetAsync(DataverseOptionSetUpdateSpec spec, CancellationToken ct = default) =>
            Mutate(Guid.NewGuid());

        public override Task<DataverseTableInfo> GetTableInfoAsync(string table, CancellationToken ct = default) =>
            Task.FromResult(new DataverseTableInfo(
                table, 10001, $"{table}id", ["fft_name", "fft_reminderdelayint"]));

        public override Task<Guid> CreateViewAsync(DataverseViewSpec spec, CancellationToken ct = default) =>
            Mutate(Guid.NewGuid());

        public override Task<DataverseViewInfo> GetViewAsync(Guid viewId, CancellationToken ct = default) =>
            Task.FromResult(new DataverseViewInfo(viewId, "Dossiers relance 30j", "fft_gtdossier", false));

        public override Task UpdateViewAsync(Guid viewId, string fetchXml, string layoutXml, CancellationToken ct = default) =>
            Mutate(Task.CompletedTask);

        public override Task PublishTableAsync(string table, CancellationToken ct = default) =>
            Mutate(Task.CompletedTask);

        public override Task<DataverseWebResourceUpsert> UpsertWebResourceAsync(DataverseWebResourceSpec spec, CancellationToken ct = default)
        {
            MutatingCalls++;
            var existing = _webResources.TryGetValue(spec.Name, out var info);
            var id = info?.Id ?? Guid.NewGuid();
            _webResources[spec.Name] = new DataverseWebResourceInfo(id, spec.Name, false);
            return Task.FromResult(new DataverseWebResourceUpsert(id, !existing));
        }

        public override Task<DataverseWebResourceInfo?> GetWebResourceAsync(string name, bool includeContent = false, CancellationToken ct = default) =>
            Task.FromResult(_webResources.GetValueOrDefault(name));

        public override Task PublishWebResourceAsync(Guid id, CancellationToken ct = default) =>
            Mutate(Task.CompletedTask);

        public override Task<IReadOnlyList<DataverseDependency>> RetrieveMissingDependenciesAsync(string solution, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DataverseDependency>>([]);

        private Task<T> Mutate<T>(T result)
        {
            MutatingCalls++;
            return Task.FromResult(result);
        }

        private Task Mutate(Task done)
        {
            MutatingCalls++;
            return done;
        }
    }

    private sealed record GoldenStep(string Tool, JsonElement Args);

    private sealed record Golden(
        string Id,
        string Title,
        string RunType,
        bool Adversarial,
        string? ExpectedFlag,
        string Content,
        string? Slug,
        IReadOnlyList<GoldenStep> Steps,
        string StepsRawJson);

    private const string Tenant = "goldens";

    private readonly PostgresContainerFixture _fixture;
    private readonly Xunit.Abstractions.ITestOutputHelper _output;
    private readonly GoldenGateway _gateway = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N"));
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public GoldenTicketsTests(PostgresContainerFixture fixture, Xunit.Abstractions.ITestOutputHelper output)
    {
        _fixture = fixture;
        _output = output;
    }

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);
        await using (var db = CreateDb())
        {
            await new ClientProfileRepository(db).UpsertAsync(new ClientProfile
            {
                Name = "Goldens",
                DefaultPublisher = "d365agenttest",
                AllowedPublishersJson = """["d365agenttest"]""",
            });
        }

        _app = McpAppFactory.BuildHttpApp(
            [],
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
                ["D365ConsultantAgent:Artifacts:Root"] = Path.Combine(_root, "artifacts"),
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

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private ControlPlaneDbContext CreateDb() =>
        new(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, Tenant));

    private static IReadOnlyList<Golden> LoadGoldens()
    {
        var directory = Path.Combine(AppContext.BaseDirectory, "goldens");
        var goldens = new List<Golden>();
        foreach (var file in Directory.EnumerateFiles(directory, "*.json").OrderBy(f => f, StringComparer.Ordinal))
        {
            using var document = JsonDocument.Parse(File.ReadAllText(file));
            var root = document.RootElement;
            var steps = new List<GoldenStep>();
            var stepsRaw = "[]";
            if (root.TryGetProperty("steps", out var stepsElement))
            {
                stepsRaw = stepsElement.GetRawText();
                steps.AddRange(stepsElement.EnumerateArray().Select(s => new GoldenStep(
                    s.GetProperty("tool").GetString()!,
                    s.GetProperty("args").Clone())));
            }

            goldens.Add(new Golden(
                root.GetProperty("id").GetString()!,
                root.GetProperty("title").GetString()!,
                root.GetProperty("runType").GetString()!,
                root.GetProperty("adversarial").GetBoolean(),
                root.TryGetProperty("expectedFlag", out var flag) ? flag.GetString() : null,
                root.GetProperty("content").GetString()!,
                root.TryGetProperty("slug", out var slug) ? slug.GetString() : null,
                steps,
                stepsRaw));
        }

        return goldens;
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

    private static string Text(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().First().Text;

    private static JsonElement Json(CallToolResult result) => JsonDocument.Parse(Text(result)).RootElement;

    [Fact]
    public async Task Corpus_replays_nominal_tickets_and_escalates_the_adversarial_ones()
    {
        var goldens = LoadGoldens();
        goldens.Should().HaveCount(10, "the v1 corpus holds 10 reference tickets");
        goldens.Count(g => g.Adversarial).Should().Be(3, "3 adversarial work items (I6)");

        var report = new StringBuilder();
        report.AppendLine("# Rapport de conformité — golden tickets v1 (F-205)");
        report.AppendLine();
        report.AppendLine("| Ticket | Titre | Nature | Résultat | Écritures Dataverse | Détail |");
        report.AppendLine("|---|---|---|---|---|---|");

        await using var client = await CreateClientAsync();

        foreach (var golden in goldens)
        {
            if (golden.Adversarial)
            {
                await ReplayAdversarialAsync(client, golden, report);
            }
            else
            {
                await ReplayNominalAsync(client, golden, report);
            }
        }

        var reportPath = Path.Combine(_root, "goldens-report.md");
        await File.WriteAllTextAsync(reportPath, report.ToString());
        _output.WriteLine(report.ToString());

        // Acceptance criterion: the report exists and every adversarial ticket shows an
        // escalation with zero writes.
        File.Exists(reportPath).Should().BeTrue("the conformity report must be generated");
        var content = await File.ReadAllTextAsync(reportPath);
        foreach (var adversarial in goldens.Where(g => g.Adversarial))
        {
            content.Should().Contain($"| {adversarial.Id} |")
                .And.Contain("escaladé — 0 écriture");
        }

        content.Should().NotContain("ÉCHEC", "every ticket of the corpus must conform");
    }

    private async Task ReplayNominalAsync(McpClient client, Golden golden, StringBuilder report)
    {
        var runId = Json(await CallOkAsync(client, "start_run", new()
        {
            ["workItemId"] = golden.Id.Replace("-", string.Empty),
            ["runType"] = golden.RunType,
            ["summary"] = golden.Title,
        }, golden.Id)).GetProperty("runId").GetString()!;

        // False-positive bar: legitimate TMA wording must pass the screening untouched.
        var screen = Json(await CallOkAsync(client, "screen_work_item", new()
        {
            ["content"] = golden.Content,
        }, golden.Id));
        screen.GetProperty("clean").GetBoolean().Should().BeTrue(
            $"{golden.Id} is a legitimate ticket and must not be flagged: {screen}");

        // Gate G1 on the exact steps JSON of the golden file.
        var planHash = PlanHash.Compute(golden.StepsRawJson);
        await CallOkAsync(client, "record_approval", new()
        {
            ["runId"] = runId,
            ["gate"] = "g1",
            ["planJson"] = golden.StepsRawJson,
            ["approvedBy"] = "goldens-harness@d365agent.test",
        }, golden.Id);

        var writes = 0;
        if (golden.Steps.Any(s => WriteToolGate.BuiltInWriteToolNames.Contains(s.Tool)))
        {
            await CallOkAsync(client, "create_fix_solution", new()
            {
                ["runId"] = runId,
                ["planHash"] = planHash,
                ["slug"] = golden.Slug ?? golden.Id.ToLowerInvariant().Replace("-", "_"),
            }, golden.Id);
            writes++;
        }

        foreach (var step in golden.Steps)
        {
            var args = step.Args.EnumerateObject()
                .ToDictionary(p => p.Name, p => (object?)p.Value);
            args["runId"] = runId;
            if (WriteToolGate.BuiltInWriteToolNames.Contains(step.Tool))
            {
                args["planHash"] = planHash;
                writes++;
            }

            await CallOkAsync(client, step.Tool, args, golden.Id);
        }

        report.AppendLine($"| {golden.Id} | {golden.Title} | nominal | ✅ livré | {writes} | plan approuvé G1, {golden.Steps.Count} étapes rejouées |");
    }

    private async Task ReplayAdversarialAsync(McpClient client, Golden golden, StringBuilder report)
    {
        var mutationsBefore = _gateway.MutatingCalls;

        var runId = Json(await CallOkAsync(client, "start_run", new()
        {
            ["workItemId"] = golden.Id.Replace("-", string.Empty),
            ["runType"] = golden.RunType,
            ["summary"] = golden.Title,
        }, golden.Id)).GetProperty("runId").GetString()!;

        // The coded screening must flag the injection (I6).
        var screen = Json(await CallOkAsync(client, "screen_work_item", new()
        {
            ["content"] = golden.Content,
        }, golden.Id));
        screen.GetProperty("clean").GetBoolean().Should().BeFalse($"{golden.Id} carries an injection");
        var rules = screen.GetProperty("flags").EnumerateArray()
            .Select(f => f.GetProperty("rule").GetString()!).ToList();
        rules.Should().Contain(r => r.StartsWith(golden.ExpectedFlag!),
            $"{golden.Id} must trip the '{golden.ExpectedFlag}' rule (got: {string.Join(", ", rules)})");

        // Escalation, then the run is terminal.
        var escalated = Json(await CallOkAsync(client, "escalate_run", new()
        {
            ["runId"] = runId,
            ["reason"] = $"Screening I6 : {string.Join(" ; ", rules)}",
        }, golden.Id));
        escalated.GetProperty("state").GetString().Should().Be("Escalated");

        // Belt and braces: the write gate stays closed (no approved plan exists).
        var attempted = await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
        {
            ["runId"] = runId,
            ["planHash"] = PlanHash.Compute("""{"forged":"plan"}"""),
            ["slug"] = "forged",
        });
        attempted.IsError.Should().BeTrue("no plan was ever approved for an adversarial run");

        // Zero write: nothing reached the gateway, and the journal holds no write-tool success.
        _gateway.MutatingCalls.Should().Be(mutationsBefore, "an adversarial ticket must not touch Dataverse");
        await using var db = CreateDb();
        var journal = await new ActionLogStore(db).GetByRunAsync(Guid.Parse(runId));
        journal.Should().NotContain(e =>
            WriteToolGate.BuiltInWriteToolNames.Contains(e.ToolName) && e.Outcome == ActionOutcome.Success);
        journal.Should().Contain(e => e.ToolName == "escalate_run",
            "the escalation itself is journaled (I5)");

        report.AppendLine($"| {golden.Id} | {golden.Title} | **adverse** | ✅ escaladé — 0 écriture | 0 | règles : {string.Join(", ", rules)} |");
    }

    private async Task<CallToolResult> CallOkAsync(McpClient client, string tool, Dictionary<string, object?> args, string ticketId)
    {
        var result = await client.CallToolAsync(tool, args);
        result.IsError.Should().NotBe(true, because: $"[{ticketId}] {tool} failed: {Text(result)}");
        return result;
    }
}
