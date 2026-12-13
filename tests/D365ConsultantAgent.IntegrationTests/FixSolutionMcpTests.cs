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
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-101 over MCP HTTP with a stubbed Dataverse gateway: the first real write tool goes through
/// the central I2 gate, honours the publisher whitelist, and leaves journal + usage rows.
/// </summary>
[Collection("postgres")]
public class FixSolutionMcpTests : IAsyncLifetime
{
    private sealed class StubGateway : DataverseGatewayStubBase
    {
        public List<DataverseSolutionSpec> Created { get; } = [];

        public override Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DataversePublisher>>(
            [
                new DataversePublisher(Guid.NewGuid(), "acmepub", "Acme", "cts", false),
                new DataversePublisher(Guid.NewGuid(), "DefaultPublisherorg", "Default", "new", true),
            ]);

        public override Task<Guid> CreateSolutionAsync(DataverseSolutionSpec spec, CancellationToken cancellationToken = default)
        {
            Created.Add(spec);
            return Task.FromResult(Guid.NewGuid());
        }
    }

    private const string Tenant = "mcp_fix";
    private const string Plan = """{"workItem":"WI-9200","steps":[{"op":"create_fix_solution","slug":"delai_relance"}]}""";

    private readonly PostgresContainerFixture _fixture;
    private readonly StubGateway _gateway = new();
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public FixSolutionMcpTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);
        await using (var db = CreateDb())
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
    }

    private ControlPlaneDbContext CreateDb() =>
        new(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, Tenant));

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
    public async Task Create_fix_solution_full_scenario_gate_whitelist_journal_usage()
    {
        await using var client = await CreateClientAsync();

        var runId = JsonDocument.Parse(ResultText(await client.CallToolAsync("start_run", new Dictionary<string, object?>
        {
            ["workItemId"] = "WI-9200",
        }))).RootElement.GetProperty("runId").GetString()!;
        var planHash = PlanHash.Compute(Plan);

        // 1. The write gate protects the real tool: no approval → refusal.
        var gated = await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
        {
            ["runId"] = runId,
            ["planHash"] = planHash,
            ["slug"] = "delai_relance",
        });
        gated.IsError.Should().BeTrue("create_fix_solution must be behind the I2 gate");
        _gateway.Created.Should().BeEmpty();

        await client.CallToolAsync("record_approval", new Dictionary<string, object?>
        {
            ["runId"] = runId,
            ["gate"] = "g1",
            ["planJson"] = Plan,
            ["approvedBy"] = "consultant@consultancy.example",
        });

        // 2. Whitelist still enforced after approval.
        var refused = await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
        {
            ["runId"] = runId,
            ["planHash"] = planHash,
            ["slug"] = "delai_relance",
            ["publisher"] = "rogue_publisher",
        });
        refused.IsError.Should().BeTrue();
        ResultText(refused).Should().Contain("whitelist");

        // 3. Nominal creation with the profile's default publisher.
        var created = await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
        {
            ["runId"] = runId,
            ["planHash"] = planHash,
            ["slug"] = "delai_relance",
        });
        created.IsError.Should().NotBe(true);
        var payload = JsonDocument.Parse(ResultText(created)).RootElement;
        payload.GetProperty("uniqueName").GetString().Should().Be("FIX_CTS_WI9200_delai_relance");
        _gateway.Created.Should().ContainSingle();

        // 4. Journal + usage persisted (acceptance criterion 2).
        await using var db = CreateDb();
        var journal = await new ActionLogStore(db).GetByRunAsync(Guid.Parse(runId));
        journal.Should().Contain(e => e.ToolName == "create_fix_solution" && e.Outcome == ActionOutcome.Success);
        journal.Should().Contain(e => e.ToolName == "create_fix_solution" && e.Outcome == ActionOutcome.Refused);

        var usage = await db.UsageRecords.Where(u => u.RunId == Guid.Parse(runId)).ToListAsync();
        usage.Should().HaveCount(2, "each write tool call (refused and successful) is billed/tracked");
        usage.Should().OnlyContain(u => u.Kind == UsageKind.WriteToolCall && u.Unit == "call");
    }
}
