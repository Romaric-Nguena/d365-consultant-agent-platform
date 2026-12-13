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
/// F-706 : compléter le cas « mise à jour de plugin ». Un step existant peut être **désactivé**
/// (état porté dans la FIX) puis **retiré**, sous la gate I2 et journalisé ; un step inexistant est
/// refusé proprement.
/// </summary>
[Collection("postgres")]
public class PluginStepChangeMcpTests : IAsyncLifetime
{
    private const string KnownStep = "Acme.Plugins.AccountPostCreatePlugin: Create of account";

    private sealed class StubGateway : DataverseGatewayStubBase
    {
        private readonly Guid _stepId = Guid.NewGuid();

        public bool? Disabled { get; private set; }
        public Guid? Deleted { get; private set; }
        public Guid? AddedToFix { get; private set; }

        public override Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DataversePublisher>>(
                [new DataversePublisher(Guid.NewGuid(), "d365agenttest", "D365ConsultantAgent Test", "fft", false)]);

        public override Task<Guid> CreateSolutionAsync(DataverseSolutionSpec spec, CancellationToken ct = default) =>
            Task.FromResult(Guid.NewGuid());

        public override Task<DataversePublisher> GetSolutionPublisherAsync(string solution, CancellationToken ct = default) =>
            Task.FromResult(new DataversePublisher(Guid.NewGuid(), "d365agenttest", "D365ConsultantAgent Test", "fft", false));

        public override Task<Guid?> FindPluginStepAsync(string stepName, CancellationToken ct = default) =>
            Task.FromResult(stepName == KnownStep ? _stepId : (Guid?)null);

        public override Task SetPluginStepStateAsync(Guid stepId, bool disabled, CancellationToken ct = default)
        {
            Disabled = disabled;
            return Task.CompletedTask;
        }

        public override Task DeletePluginStepAsync(Guid stepId, CancellationToken ct = default)
        {
            Deleted = stepId;
            return Task.CompletedTask;
        }

        public override Task AddSolutionComponentAsync(string s, int t, Guid c, bool a, bool d, CancellationToken ct = default)
        {
            AddedToFix = c;
            return Task.CompletedTask;
        }
    }

    private const string Tenant = "mcp_stepchange";
    private const string Plan = """{"workItem":"WI-706","steps":[{"op":"disable_step"}]}""";

    private readonly PostgresContainerFixture _fixture;
    private readonly StubGateway _gateway = new();
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public PluginStepChangeMcpTests(PostgresContainerFixture fixture) => _fixture = fixture;

    public async Task InitializeAsync()
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);
        await using (var db = CreateDb())
        {
            await new ClientProfileRepository(db).UpsertAsync(new ClientProfile
            {
                Name = "Step Change",
                DefaultPublisher = "d365agenttest",
                AllowedPublishersJson = """["d365agenttest"]""",
            });
        }

        _app = McpAppFactory.BuildHttpApp(
            [],
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
                ["D365ConsultantAgent:Artifacts:Root"] = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N")),
            },
            services => services.AddSingleton<IDataverseGateway>(_gateway));
        _app.Urls.Add("http://127.0.0.1:0");
        await _app.StartAsync();
        _baseUrl = _app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }
    }

    private ControlPlaneDbContext CreateDb() => new(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, Tenant));

    private static string Text(CallToolResult result) => result.Content.OfType<TextContentBlock>().First().Text;

    private static JsonElement Json(CallToolResult result) => JsonDocument.Parse(Text(result)).RootElement;

    [Fact]
    public async Task A_step_can_be_disabled_then_removed_and_a_missing_step_is_refused()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{_baseUrl}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { [TenantResolutionMiddleware.TenantHeaderName] = Tenant },
        });
        await using var client = await McpClient.CreateAsync(transport);

        var runId = Json(await CallOkAsync(client, "start_run", new() { ["workItemId"] = "WI-706" }))
            .GetProperty("runId").GetString()!;
        var planHash = PlanHash.Compute(Plan);

        // La gate I2 couvre les nouveaux tools : sans approbation, refus.
        (await client.CallToolAsync("disable_step", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["stepName"] = KnownStep,
        })).IsError.Should().BeTrue("disable_step est un tool d'écriture derrière la gate");

        await CallOkAsync(client, "record_approval", new()
        {
            ["runId"] = runId, ["gate"] = "g1", ["planJson"] = Plan, ["approvedBy"] = "consultant@consultancy.example",
        });
        await CallOkAsync(client, "create_fix_solution", new() { ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "step_change" });

        // Désactivation : état porté dans la FIX.
        var disabled = Json(await CallOkAsync(client, "disable_step", new()
        {
            ["runId"] = runId, ["planHash"] = planHash, ["stepName"] = KnownStep,
        }));
        disabled.GetProperty("operation").GetString().Should().Be("disable_step");
        _gateway.Disabled.Should().BeTrue();
        _gateway.AddedToFix.Should().NotBeNull("le step désactivé rejoint la FIX pour voyager jusqu'à REL");

        // Retrait.
        var removed = Json(await CallOkAsync(client, "remove_step", new()
        {
            ["runId"] = runId, ["planHash"] = planHash, ["stepName"] = KnownStep,
        }));
        removed.GetProperty("operation").GetString().Should().Be("remove_step");
        _gateway.Deleted.Should().NotBeNull();

        // Step inexistant → refus propre.
        var missing = await client.CallToolAsync("remove_step", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["stepName"] = "Nope: Update of account",
        });
        missing.IsError.Should().BeTrue();
        Text(missing).Should().Contain("does not exist");

        // Journal (I5) : les deux opérations sont tracées.
        await using var db = CreateDb();
        var tools = (await new ActionLogStore(db).GetByRunAsync(Guid.Parse(runId))).Select(e => e.ToolName).ToList();
        tools.Should().Contain(["disable_step", "remove_step"]);
    }

    private async Task<CallToolResult> CallOkAsync(McpClient client, string tool, Dictionary<string, object?> args)
    {
        var result = await client.CallToolAsync(tool, args);
        result.IsError.Should().NotBe(true, because: $"{tool} failed: {Text(result)}");
        return result;
    }
}
