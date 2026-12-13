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
/// F-103 over MCP HTTP with a stubbed gateway: schema tools behind the I2 gate, prefix
/// enforcement server-side, auto-add to the FIX segmented.
/// </summary>
[Collection("postgres")]
public class SchemaToolsMcpTests : IAsyncLifetime
{
    private sealed class StubGateway : DataverseGatewayStubBase
    {
        public record AddCall(int Type, Guid Id, bool NoSubcomponents);

        public List<AddCall> Adds { get; } = [];

        public Guid EntityId { get; } = Guid.NewGuid();

        public Guid PrimaryAttrId { get; } = Guid.NewGuid();

        public override Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DataversePublisher>>(
                [new DataversePublisher(Guid.NewGuid(), "acmepub", "Acme", "cts", false)]);

        public override Task<Guid> CreateSolutionAsync(DataverseSolutionSpec spec, CancellationToken cancellationToken = default) =>
            Task.FromResult(Guid.NewGuid());

        public override Task<DataversePublisher> GetSolutionPublisherAsync(string solutionUniqueName, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DataversePublisher(Guid.NewGuid(), "acmepub", "Acme", "cts", false));

        public override Task<DataverseTableCreation> CreateTableAsync(DataverseTableSpec spec, CancellationToken cancellationToken = default) =>
            Task.FromResult(new DataverseTableCreation(EntityId, PrimaryAttrId, spec.SchemaName.ToLowerInvariant()));

        public override Task AddSolutionComponentAsync(string solutionUniqueName, int componentType, Guid componentId, bool addRequiredComponents, bool doNotIncludeSubcomponents, CancellationToken cancellationToken = default)
        {
            Adds.Add(new AddCall(componentType, componentId, doNotIncludeSubcomponents));
            return Task.CompletedTask;
        }

        public DataverseColumnUpdateSpec? ColumnUpdate { get; private set; }

        public override Task<Guid> UpdateColumnAsync(DataverseColumnUpdateSpec spec, CancellationToken cancellationToken = default)
        {
            if (spec.TableLogicalName == "account")
            {
                throw new DataverseGatewayException("The column 'account.name' is managed and cannot be modified (customize via unmanaged layers only).");
            }

            ColumnUpdate = spec;
            return Task.FromResult(Guid.NewGuid());
        }

        public override Task<Guid> UpdateTableAsync(DataverseTableUpdateSpec spec, CancellationToken cancellationToken = default) =>
            Task.FromResult(Guid.NewGuid());

        public override Task<Guid> UpdateGlobalOptionSetAsync(DataverseOptionSetUpdateSpec spec, CancellationToken cancellationToken = default) =>
            Task.FromResult(Guid.NewGuid());
    }

    private const string Tenant = "mcp_schema";
    private const string Plan = """{"workItem":"WI-9400","steps":[{"op":"create_table"}]}""";

    private readonly PostgresContainerFixture _fixture;
    private readonly StubGateway _gateway = new();
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public SchemaToolsMcpTests(PostgresContainerFixture fixture)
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

    [Fact]
    public async Task Create_table_is_gated_prefix_checked_and_segmented()
    {
        await using var client = await CreateClientAsync();
        var planHash = PlanHash.Compute(Plan);

        var runId = JsonDocument.Parse(Text(await client.CallToolAsync("start_run", new Dictionary<string, object?>
        {
            ["workItemId"] = "WI-9400",
        }))).RootElement.GetProperty("runId").GetString()!;
        await client.CallToolAsync("record_approval", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["gate"] = "g1", ["planJson"] = Plan, ["approvedBy"] = "consultant@consultancy.example",
        });
        await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "schema_test",
        });

        // I2 gate protects create_table.
        var gated = await client.CallToolAsync("create_table", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = PlanHash.Compute("tampered"),
            ["schemaName"] = "cts_invoice", ["displayName"] = "Invoice",
        });
        gated.IsError.Should().BeTrue("create_table must be behind the I2 gate");

        // Criterion 2: non-compliant prefix → clean refusal.
        var refused = await client.CallToolAsync("create_table", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["schemaName"] = "new_invoice", ["displayName"] = "Invoice",
        });
        refused.IsError.Should().BeTrue();
        Text(refused).Should().Contain("prefix 'cts_'");
        _gateway.Adds.Should().BeEmpty();

        // Compliant creation: the new table joins the FIX complete (I4 applies to existing tables).
        var created = await client.CallToolAsync("create_table", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["schemaName"] = "cts_invoice", ["displayName"] = "Invoice",
        });
        created.IsError.Should().NotBe(true, because: Text(created));
        var payload = JsonDocument.Parse(Text(created)).RootElement;
        payload.GetProperty("componentsAddedToFix").GetArrayLength().Should().Be(1);
        _gateway.Adds.Should().ContainSingle(a => a.Type == 1)
            .Which.NoSubcomponents.Should().BeFalse(
                "a table created by the run joins the FIX complete (F-204); I4 applies to existing tables");

        // F-204b: the per-type naming convention is enforced through MCP with an actionable message.
        var badNaming = await client.CallToolAsync("create_column", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["table"] = "cts_invoice", ["schemaName"] = "cts_delay", ["displayName"] = "Delay", ["type"] = "integer",
        });
        badNaming.IsError.Should().BeTrue("an integer column must carry the 'int' suffix");
        Text(badNaming).Should().Contain("naming convention").And.Contain("int");

        // F-103b — update tools: legacy prefix accepted, gated, managed refused cleanly.
        var updated = await client.CallToolAsync("update_column", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["table"] = "new_legacy", ["column"] = "new_delay", ["displayName"] = "Delay (days)",
        });
        updated.IsError.Should().NotBe(true, because: Text(updated));
        _gateway.ColumnUpdate!.TableLogicalName.Should().Be("new_legacy", "legacy prefixes are allowed on updates");

        var managed = await client.CallToolAsync("update_column", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["table"] = "account", ["column"] = "name", ["displayName"] = "Hacked",
        });
        managed.IsError.Should().BeTrue();
        Text(managed).Should().Contain("managed");

        var tableUpdated = await client.CallToolAsync("update_table", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["table"] = "cts_invoice", ["description"] = "Customer invoices",
        });
        tableUpdated.IsError.Should().NotBe(true, because: Text(tableUpdated));

        var optionSetUpdated = await client.CallToolAsync("update_optionset", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["name"] = "cts_status", ["addOptions"] = new[] { "On hold" },
        });
        optionSetUpdated.IsError.Should().NotBe(true, because: Text(optionSetUpdated));
    }
}
