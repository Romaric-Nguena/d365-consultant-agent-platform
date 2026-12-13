using System.Text.Json;
using System.Xml.Linq;
using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.ControlPlane.Repositories;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;
using D365ConsultantAgent.Mcp;
using D365ConsultantAgent.Mcp.Tenancy;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.PowerPlatform.Dataverse.Client;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-501 acceptance criterion on the real Dev environment: the 4 operations applied to a real
/// form, the form still LOADS in the app afterwards (the platform re-parses the FormXML on
/// retrieve — a structurally invalid patch would be rejected at update time), and an invalid
/// operation (phantom column) is refused. Also covers the #7 extension (library + handler).
/// </summary>
[Collection("postgres")]
[Trait("Category", "RequiresDataverse")]
public class RealFormPatchTests : IAsyncLifetime
{
    private const string Tenant = "real_forms";

    private readonly PostgresContainerFixture _fixture;
    private WebApplication? _app;
    private string _baseUrl = string.Empty;
    private DataverseConnectionOptions _options = null!;

    public RealFormPatchTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        _options = DataverseTestConfiguration.Load();
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);
        await using (var db = new ControlPlaneDbContext(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, Tenant)))
        {
            await new ClientProfileRepository(db).UpsertAsync(new ClientProfile
            {
                Name = "Forms réel",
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
                ["Dataverse:Url"] = _options.Url,
                ["Dataverse:AuthMode"] = _options.AuthMode.ToString(),
                ["Dataverse:ClientId"] = _options.ClientId,
                ["Dataverse:ClientSecret"] = _options.ClientSecret,
                ["Dataverse:Username"] = _options.Username,
                ["Dataverse:Password"] = _options.Password,
                ["Dataverse:TenantId"] = _options.TenantId,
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

    private static string Text(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().First().Text;

    private static JsonElement Json(CallToolResult result) => JsonDocument.Parse(Text(result)).RootElement;

    [Fact]
    public async Task The_four_operations_apply_and_the_form_still_loads()
    {
        var suffix = Random.Shared.Next(1000, 9999).ToString();
        var workItem = $"WI{suffix}";
        var table = $"fft_form{suffix}";
        var column = "fft_delayint";
        string? fix = null;

        using var serviceClient = new ServiceClient(DataverseConnectionStringBuilder.Build(_options));
        serviceClient.IsReady.Should().BeTrue(serviceClient.LastError);

        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{_baseUrl}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { [TenantResolutionMiddleware.TenantHeaderName] = Tenant },
        });
        await using var client = await McpClient.CreateAsync(transport);

        try
        {
            // Arrange: run + FIX + table + column (the platform creates a main form with the table).
            var plan = $$"""{"workItem":"{{workItem}}","steps":[{"op":"patch_form","table":"{{table}}"}]}""";
            var planHash = PlanHash.Compute(plan);
            var runId = Json(await CallOkAsync(client, "start_run", new()
            {
                ["workItemId"] = workItem, ["runType"] = "evolution", ["summary"] = "F-501 form patch",
            })).GetProperty("runId").GetString()!;
            await CallOkAsync(client, "record_approval", new()
            {
                ["runId"] = runId, ["gate"] = "g1", ["planJson"] = plan, ["approvedBy"] = "consultant@esn.example",
            });
            fix = Json(await CallOkAsync(client, "create_fix_solution", new()
            {
                ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "form_e2e",
            })).GetProperty("uniqueName").GetString()!;
            await CallOkAsync(client, "create_table", new()
            {
                ["runId"] = runId, ["planHash"] = planHash,
                ["schemaName"] = table, ["displayName"] = $"FF Form {suffix}",
            });
            await CallOkAsync(client, "create_column", new()
            {
                ["runId"] = runId, ["planHash"] = planHash,
                ["table"] = table, ["schemaName"] = column, ["displayName"] = "Delai", ["type"] = "integer",
            });

            // Read the real form and its existing section (created by the platform).
            var described = Json(await CallOkAsync(client, "get_form_xml", new() { ["table"] = table }));
            var section = described.GetProperty("sections").EnumerateArray().First().GetString()!;
            described.GetProperty("isManaged").GetBoolean().Should().BeFalse();

            // Invalid operation → refused before any write (criterion 2).
            var refused = await client.CallToolAsync("patch_form", new Dictionary<string, object?>
            {
                ["runId"] = runId, ["planHash"] = planHash, ["table"] = table,
                ["operations"] = new object[] { new { op = "add_field", column = "fft_ghost", section } },
            });
            refused.IsError.Should().BeTrue("a phantom column must be refused");
            Text(refused).Should().Contain("fft_ghost");

            // Criterion 1: the four operations on a real form, in one call.
            var patched = Json(await CallOkAsync(client, "patch_form", new()
            {
                ["runId"] = runId, ["planHash"] = planHash, ["table"] = table,
                ["operations"] = new object[]
                {
                    new { op = "add_field", column, section, label = "Delai de relance" },
                    new { op = "add_tab", name = "fft_relance", label = "Relance", section = "fft_delais" },
                    new { op = "move_section", section, targetTab = "fft_relance" },
                    new { op = "set_visibility", targetType = "field", target = column, visible = false },
                },
            }));
            patched.GetProperty("appliedOperations").GetArrayLength().Should().Be(4);
            var formId = Guid.Parse(patched.GetProperty("formId").GetString()!);

            // The form still LOADS: the platform returns it and the XML re-parses with our edits.
            var stored = serviceClient.Retrieve("systemform", formId, new ColumnSet("formxml", "formjson"));
            var storedXml = stored.GetAttributeValue<string>("formxml");
            var document = XDocument.Parse(storedXml);
            document.Descendants("control")
                .Should().Contain(c => (string?)c.Attribute("datafieldname") == column,
                    "the added field must survive the platform round-trip");
            document.Descendants("tab").Should().Contain(t => (string?)t.Attribute("name") == "fft_relance");

            // Platform-generated sections carry no name — they are addressed by id.
            document.Descendants("section").Single(s => FormXmlEngine.Identify(s) == section)
                .Ancestors("tab").Single().Attribute("name")!.Value.Should().Be("fft_relance", "the section moved");
            document.Descendants("control").Single(c => (string?)c.Attribute("datafieldname") == column)
                .Parent!.Attribute("visible")!.Value.Should().Be("false");

            // The form is carried by the FIX. Here the table was created by the same run, so it
            // sits in the FIX COMPLETE (ADR-005) and already embarks its forms — the platform
            // does not list the form as a separate row. On a pre-existing table the form would
            // appear as its own type-60 component (the service adds it either way).
            using var gateway = new ServiceClientDataverseGateway(_options);
            var components = await gateway.GetSolutionComponentsAsync(fix);
            components.Should().Contain(
                c => (c.ComponentType == 60 && c.ObjectId == formId)
                    || (c.ComponentType == 1 && c.RootComponentBehavior == 0),
                "the patched form must ship in the FIX, directly or under its complete table root");

            // Extension #7: attach a JS library and bind an onload handler on the real form.
            var jsName = $"fft_/js/form{suffix}.js";
            await CallOkAsync(client, "upsert_webresource", new()
            {
                ["runId"] = runId, ["planHash"] = planHash, ["name"] = jsName,
                ["javascript"] = "function onLoad(executionContext) { var f = executionContext.getFormContext(); }",
            });
            await CallOkAsync(client, "patch_form", new()
            {
                ["runId"] = runId, ["planHash"] = planHash, ["table"] = table,
                ["operations"] = new object[]
                {
                    new { op = "add_form_library", webResourceName = jsName },
                    new { op = "bind_form_event", eventName = "onload", libraryName = jsName, functionName = "onLoad" },
                },
            });

            var withScript = XDocument.Parse(
                serviceClient.Retrieve("systemform", formId, new ColumnSet("formxml")).GetAttributeValue<string>("formxml"));
            withScript.Descendants("Library").Should().Contain(l => (string?)l.Attribute("name") == jsName);
            withScript.Descendants("Handler").Should().Contain(h => (string?)h.Attribute("functionName") == "onLoad");
        }
        finally
        {
            TryDeleteSolution(serviceClient, fix);
            try
            {
                serviceClient.Execute(new DeleteEntityRequest { LogicalName = table });
            }
            catch
            {
                // Best-effort cleanup.
            }
        }
    }

    private static void TryDeleteSolution(ServiceClient client, string? uniqueName)
    {
        if (uniqueName is null)
        {
            return;
        }

        try
        {
            var query = new QueryExpression("solution")
            {
                ColumnSet = new ColumnSet("solutionid"),
                Criteria = { Conditions = { new ConditionExpression("uniquename", ConditionOperator.Equal, uniqueName) } },
            };
            var record = client.RetrieveMultiple(query).Entities.FirstOrDefault();
            if (record is not null)
            {
                client.Delete("solution", record.Id);
            }
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    private async Task<CallToolResult> CallOkAsync(McpClient client, string tool, Dictionary<string, object?> args)
    {
        var result = await client.CallToolAsync(tool, args);
        result.IsError.Should().NotBe(true, because: $"{tool} failed: {Text(result)}");
        return result;
    }
}
