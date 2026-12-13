using System.Text.Json;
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
/// F-503 acceptance criteria on the real Dev environment: a JavaScript button and a
/// configuration-only button created on a real table, updated, hidden, present in the FIX;
/// a missing web resource and a classic (non-migrated) command are refused.
/// </summary>
[Collection("postgres")]
[Trait("Category", "RequiresDataverse")]
public class RealCommandBarTests : IAsyncLifetime
{
    private const string Tenant = "real_commands";

    private readonly PostgresContainerFixture _fixture;
    private WebApplication? _app;
    private string _baseUrl = string.Empty;
    private DataverseConnectionOptions _options = null!;

    public RealCommandBarTests(PostgresContainerFixture fixture)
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
                Name = "Commands réel",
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
    public async Task Buttons_with_and_without_javascript_on_the_real_environment()
    {
        var suffix = Random.Shared.Next(1000, 9999).ToString();
        var table = $"fft_cmd{suffix}";
        var jsName = $"fft_/js/cmd{suffix}.js";
        string? fix = null;
        var createdCommands = new List<Guid>();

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
            var plan = $$"""{"workItem":"WI{{suffix}}","steps":[{"op":"commandbar"}]}""";
            var planHash = PlanHash.Compute(plan);
            var runId = Json(await CallOkAsync(client, "start_run", new()
            {
                ["workItemId"] = $"WI{suffix}", ["runType"] = "evolution", ["summary"] = "F-503 command bar",
            })).GetProperty("runId").GetString()!;
            await CallOkAsync(client, "record_approval", new()
            {
                ["runId"] = runId, ["gate"] = "g1", ["planJson"] = plan, ["approvedBy"] = "consultant@esn.example",
            });
            fix = Json(await CallOkAsync(client, "create_fix_solution", new()
            {
                ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "command_e2e",
            })).GetProperty("uniqueName").GetString()!;
            await CallOkAsync(client, "create_table", new()
            {
                ["runId"] = runId, ["planHash"] = planHash,
                ["schemaName"] = table, ["displayName"] = $"FF Cmd {suffix}",
            });

            // A missing web resource is refused before anything is written.
            var ghost = await client.CallToolAsync("add_command_button", new Dictionary<string, object?>
            {
                ["runId"] = runId, ["planHash"] = planHash, ["table"] = table, ["label"] = "Fantome",
                ["javaScriptWebResource"] = "fft_/js/ghost.js", ["javaScriptFunction"] = "Ghost.run",
            });
            ghost.IsError.Should().BeTrue();
            Text(ghost).Should().Contain("does not exist");

            // Criterion 2: configuration-only button (no JavaScript at all).
            var plain = Json(await CallOkAsync(client, "add_command_button", new()
            {
                ["runId"] = runId, ["planHash"] = planHash, ["table"] = table,
                ["label"] = "Recalculer", ["tooltip"] = "Relance le calcul",
            }));
            plain.GetProperty("actionType").GetString().Should().Be("None");
            createdCommands.Add(Guid.Parse(plain.GetProperty("commandId").GetString()!));

            // Criterion 1: JavaScript button on a real web resource.
            await CallOkAsync(client, "upsert_webresource", new()
            {
                ["runId"] = runId, ["planHash"] = planHash, ["name"] = jsName,
                ["javascript"] = "var Cmd = { onValidate: function (ctx) { return true; } };",
            });
            var scripted = Json(await CallOkAsync(client, "add_command_button", new()
            {
                ["runId"] = runId, ["planHash"] = planHash, ["table"] = table,
                ["label"] = "Valider", ["location"] = "MainGrid",
                ["javaScriptWebResource"] = jsName, ["javaScriptFunction"] = "Cmd.onValidate",
            }));
            scripted.GetProperty("actionType").GetString().Should().Be("JavaScript");
            var scriptedId = Guid.Parse(scripted.GetProperty("commandId").GetString()!);
            var scriptedUniqueName = scripted.GetProperty("uniqueName").GetString()!;
            createdCommands.Add(scriptedId);

            // Both are stored as modern commands and visible through the read tool.
            var listed = Json(await CallOkAsync(client, "list_command_buttons", new() { ["table"] = table }));
            listed.EnumerateArray().Select(c => c.GetProperty("label").GetString())
                .Should().Contain(["Recalculer", "Valider"]);

            // Criterion 2 (update) and criterion 3 (hide) on the real environment.
            await CallOkAsync(client, "update_command_button", new()
            {
                ["runId"] = runId, ["planHash"] = planHash,
                ["uniqueName"] = scriptedUniqueName, ["label"] = "Valider la facture", ["sequence"] = 20,
            });
            var hidden = Json(await CallOkAsync(client, "hide_command_button", new()
            {
                ["runId"] = runId, ["planHash"] = planHash, ["uniqueName"] = scriptedUniqueName,
            }));
            hidden.GetProperty("hidden").GetBoolean().Should().BeTrue();

            var stored = serviceClient.Retrieve("appaction", scriptedId,
                new ColumnSet("buttonlabeltext", "hidden", "onclickeventtype", "onclickeventjavascriptfunctionname"));
            stored.GetAttributeValue<string>("buttonlabeltext").Should().Be("Valider la facture");
            stored.GetAttributeValue<bool>("hidden").Should().BeTrue();
            stored.GetAttributeValue<string>("onclickeventjavascriptfunctionname").Should().Be("Cmd.onValidate");

            // Criterion 3: a classic (non-migrated) command is refused with the reason.
            var classic = await client.CallToolAsync("hide_command_button", new Dictionary<string, object?>
            {
                ["runId"] = runId, ["planHash"] = planHash,
                ["uniqueName"] = "Mscrm.Form.account.Delete!account!0",
            });
            classic.IsError.Should().BeTrue();
            Text(classic).Should().Contain("classic command");

            // The buttons ship in the FIX.
            using var gateway = new ServiceClientDataverseGateway(_options);
            var components = await gateway.GetSolutionComponentsAsync(fix);
            components.Should().Contain(c => c.ObjectId == scriptedId,
                "the command must ship in the run's FIX");
        }
        finally
        {
            foreach (var id in createdCommands)
            {
                try
                {
                    serviceClient.Delete("appaction", id);
                }
                catch
                {
                    // Best-effort cleanup.
                }
            }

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
