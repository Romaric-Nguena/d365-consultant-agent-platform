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
/// F-501 over MCP HTTP: patch_form sits behind the I2 gate, validates columns against the
/// table metadata before writing, applies operations in order and all-or-nothing, then adds
/// the form to the FIX and publishes the table.
/// </summary>
[Collection("postgres")]
public class FormToolsMcpTests : IAsyncLifetime
{
    private sealed class StubGateway : DataverseGatewayStubBase
    {
        public Guid FormId { get; } = Guid.NewGuid();

        public string FormXml { get; private set; } = """
            <form><tabs>
              <tab name="general" id="{11111111-1111-1111-1111-111111111111}" visible="true">
                <columns><column width="100%"><sections>
                  <section name="summary" id="{22222222-2222-2222-2222-222222222222}" showlabel="true" visible="true" columns="1">
                    <rows><row><cell id="{33333333-3333-3333-3333-333333333333}" showlabel="true">
                      <control id="cts_name" classid="{270BD3DB-D9AF-4782-9025-509E298DEC0A}" datafieldname="cts_name" disabled="false" />
                    </cell></row></rows>
                  </section>
                </sections></column></columns>
              </tab>
            </tabs></form>
            """;

        public bool IsManaged { get; set; }

        public List<(int Type, Guid Id)> Adds { get; } = [];

        public List<string> Published { get; } = [];

        public override Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DataversePublisher>>(
                [new DataversePublisher(Guid.NewGuid(), "d365agenttest", "D365ConsultantAgent Test", "cts", false)]);

        public override Task<Guid> CreateSolutionAsync(DataverseSolutionSpec spec, CancellationToken ct = default) =>
            Task.FromResult(Guid.NewGuid());

        public override Task<DataverseFormInfo> GetFormAsync(string table, string? formName = null, CancellationToken ct = default) =>
            Task.FromResult(new DataverseFormInfo(FormId, "Information", table, IsManaged, FormXml));

        public override Task UpdateFormXmlAsync(Guid formId, string formXml, CancellationToken ct = default)
        {
            FormXml = formXml;
            return Task.CompletedTask;
        }

        public override Task<DataverseTableInfo> GetTableInfoAsync(string table, CancellationToken ct = default) =>
            Task.FromResult(new DataverseTableInfo(table, 10042, $"{table}id", ["cts_name", "cts_delayint"]));

        public override Task AddSolutionComponentAsync(string s, int type, Guid id, bool a, bool d, CancellationToken ct = default)
        {
            Adds.Add((type, id));
            return Task.CompletedTask;
        }

        public override Task PublishTableAsync(string table, CancellationToken ct = default)
        {
            Published.Add(table);
            return Task.CompletedTask;
        }
    }

    private const string Tenant = "mcp_forms";
    private const string Plan = """{"workItem":"WI-501","steps":[{"op":"patch_form"}]}""";

    private readonly PostgresContainerFixture _fixture;
    private readonly StubGateway _gateway = new();
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public FormToolsMcpTests(PostgresContainerFixture fixture)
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
                Name = "Forms",
                DefaultPublisher = "d365agenttest",
                AllowedPublishersJson = """["d365agenttest"]""",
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

    private ControlPlaneDbContext CreateDb() =>
        new(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, Tenant));

    private static string Text(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().First().Text;

    [Fact]
    public async Task Patch_form_is_gated_validated_and_lands_in_the_fix()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{_baseUrl}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { [TenantResolutionMiddleware.TenantHeaderName] = Tenant },
        });
        await using var client = await McpClient.CreateAsync(transport);

        var runId = JsonDocument.Parse(Text(await client.CallToolAsync("start_run", new Dictionary<string, object?>
        {
            ["workItemId"] = "WI-501",
        }))).RootElement.GetProperty("runId").GetString()!;
        var planHash = PlanHash.Compute(Plan);

        // Read tool: inventory of the form, no gate.
        var described = JsonDocument.Parse(Text(await client.CallToolAsync("get_form_xml", new Dictionary<string, object?>
        {
            ["table"] = "cts_invoice",
        }))).RootElement;
        described.GetProperty("tabs").EnumerateArray().Select(t => t.GetString()).Should().Contain("general");
        described.GetProperty("boundColumns").EnumerateArray().Select(c => c.GetString()).Should().Contain("cts_name");

        // I2 gate before approval.
        var gated = await client.CallToolAsync("patch_form", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["table"] = "cts_invoice",
            ["operations"] = new object[] { new { op = "add_field", column = "cts_delayint", section = "summary" } },
        });
        gated.IsError.Should().BeTrue("patch_form is a write tool behind the gate");

        await client.CallToolAsync("record_approval", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["gate"] = "g1", ["planJson"] = Plan, ["approvedBy"] = "consultant@consultancy.example",
        });
        await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "form_patch",
        });

        // A phantom column is refused BEFORE any write (metadata check).
        var phantom = await client.CallToolAsync("patch_form", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["table"] = "cts_invoice",
            ["operations"] = new object[] { new { op = "add_field", column = "cts_ghost", section = "summary" } },
        });
        phantom.IsError.Should().BeTrue();
        Text(phantom).Should().Contain("cts_ghost").And.Contain("do not exist");
        _gateway.FormXml.Should().NotContain("cts_ghost", "nothing must be written on refusal");

        // All-or-nothing: the valid first operation must not survive the invalid second one.
        var partial = await client.CallToolAsync("patch_form", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["table"] = "cts_invoice",
            ["operations"] = new object[]
            {
                new { op = "add_tab", name = "relance" },
                new { op = "move_section", section = "summary", targetTab = "ghost_tab" },
            },
        });
        partial.IsError.Should().BeTrue();
        _gateway.FormXml.Should().NotContain("relance", "a failure anywhere leaves the live form untouched");

        // Nominal: several operations in one call, in order.
        var patched = await client.CallToolAsync("patch_form", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["table"] = "cts_invoice",
            ["operations"] = new object[]
            {
                new { op = "add_field", column = "cts_delayint", section = "summary", label = "Delai" },
                new { op = "add_tab", name = "relance", label = "Relance", section = "delais" },
                new { op = "move_section", section = "summary", targetTab = "relance" },
                new { op = "set_visibility", targetType = "field", target = "cts_name", visible = false },
                new { op = "add_form_library", webResourceName = "cts_/js/invoice_form.js" },
                new { op = "bind_form_event", eventName = "onload", libraryName = "cts_/js/invoice_form.js", functionName = "Invoice.onLoad" },
            },
        });
        patched.IsError.Should().NotBe(true, because: Text(patched));
        var payload = JsonDocument.Parse(Text(patched)).RootElement;
        payload.GetProperty("appliedOperations").GetArrayLength().Should().Be(6);
        payload.GetProperty("formName").GetString().Should().Be("Information");

        _gateway.FormXml.Should().Contain("cts_delayint").And.Contain("relance").And.Contain("Invoice.onLoad");
        _gateway.Adds.Should().Contain(a => a.Type == 60 && a.Id == _gateway.FormId, "the form joins the FIX");
        _gateway.Published.Should().Contain("cts_invoice", "the table is published so the app shows the change");

        // Managed forms are refused.
        _gateway.IsManaged = true;
        var managed = await client.CallToolAsync("patch_form", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["table"] = "cts_invoice",
            ["operations"] = new object[] { new { op = "set_visibility", targetType = "tab", target = "general", visible = false } },
        });
        managed.IsError.Should().BeTrue();
        Text(managed).Should().Contain("managed");
        _gateway.IsManaged = false;

        // Journal + usage (I5): refusals and success both traced.
        await using var db = CreateDb();
        var journal = await new ActionLogStore(db).GetByRunAsync(Guid.Parse(runId));
        journal.Should().Contain(e => e.ToolName == "patch_form" && e.Outcome == ActionOutcome.Success);
        journal.Count(e => e.ToolName == "patch_form" && e.Outcome == ActionOutcome.Refused)
            .Should().Be(4, "gate refusal (no approval yet) + phantom column + aborted batch + managed form");
    }
}
