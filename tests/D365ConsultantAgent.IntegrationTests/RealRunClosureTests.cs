using System.Text.Json;
using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.ControlPlane.Repositories;
using D365ConsultantAgent.Core.Abstractions;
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
using Microsoft.Xrm.Sdk.Metadata;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-302 acceptance criterion on the real Dev environment: after a simulated promotion, the
/// FIX container is deleted, the components SURVIVE, the run ends Closed. The pre-promotion
/// attempt is refused with the missing list.
/// </summary>
[Collection("postgres")]
[Trait("Category", "RequiresDataverse")]
public class RealRunClosureTests : IAsyncLifetime
{
    private const string Tenant = "real_closure";

    private readonly PostgresContainerFixture _fixture;
    private WebApplication? _app;
    private string _baseUrl = string.Empty;
    private DataverseConnectionOptions _options = null!;

    public RealRunClosureTests(PostgresContainerFixture fixture)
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
                Name = "Closure",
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
    public async Task After_simulated_promotion_fix_is_deleted_components_survive_run_is_closed()
    {
        var suffix = Random.Shared.Next(1000, 9999).ToString();
        var workItem = $"WI{suffix}";
        var table = $"fft_close{suffix}";
        string? release = null;

        using var serviceClient = new ServiceClient(DataverseConnectionStringBuilder.Build(_options));
        serviceClient.IsReady.Should().BeTrue(serviceClient.LastError);
        using var gateway = new ServiceClientDataverseGateway(_options);

        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{_baseUrl}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { [TenantResolutionMiddleware.TenantHeaderName] = Tenant },
        });
        await using var client = await McpClient.CreateAsync(transport);

        try
        {
            // Delivery pipeline (abridged): run + lock + G1 + FIX + table.
            var plan = $$"""{"workItem":"{{workItem}}","steps":[{"op":"create_table","schemaName":"{{table}}"}]}""";
            var planHash = PlanHash.Compute(plan);
            var runId = Json(await CallOkAsync(client, "start_run", new()
            {
                ["workItemId"] = workItem, ["runType"] = "evolution", ["summary"] = "F-302 closure",
            })).GetProperty("runId").GetString()!;
            await CallOkAsync(client, "acquire_component_locks", new()
            {
                ["runId"] = runId,
                ["components"] = new object[] { new { componentType = "table", componentId = table } },
            });
            await CallOkAsync(client, "record_approval", new()
            {
                ["runId"] = runId, ["gate"] = "g1", ["planJson"] = plan, ["approvedBy"] = "consultant@esn.example",
            });
            var fix = Json(await CallOkAsync(client, "create_fix_solution", new()
            {
                ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "closure_e2e",
            })).GetProperty("uniqueName").GetString()!;
            var tableId = Guid.Parse(Json(await CallOkAsync(client, "create_table", new()
            {
                ["runId"] = runId, ["planHash"] = planHash,
                ["schemaName"] = table, ["displayName"] = $"FF Close {suffix}",
            })).GetProperty("metadataId").GetString()!);

            // Before promotion: closure refused, FIX intact.
            var publisher = (await gateway.ListPublishersAsync()).First(p => p.UniqueName == "d365agenttest");
            release = $"REL_FFT_{suffix}";
            await gateway.CreateSolutionAsync(new DataverseSolutionSpec(release, release, publisher.Id, "F-302 release", "1.0.0"));

            var refused = await client.CallToolAsync("close_run_post_promotion", new Dictionary<string, object?>
            {
                ["runId"] = runId, ["planHash"] = planHash, ["releaseSolution"] = release,
            });
            refused.IsError.Should().BeTrue("no component was promoted yet");
            Text(refused).Should().Contain("missing from the release solution");
            SolutionExists(serviceClient, fix).Should().BeTrue("the FIX container must survive a refused closure");

            // Simulated promotion: the consultant adds the table to the release solution.
            await gateway.AddSolutionComponentAsync(release, 1, tableId, false, false);

            // Closure: verify → archive → delete container → release locks → Closed.
            var closed = Json(await CallOkAsync(client, "close_run_post_promotion", new()
            {
                ["runId"] = runId, ["planHash"] = planHash, ["releaseSolution"] = release,
            }));
            closed.GetProperty("fixDeleted").GetBoolean().Should().BeTrue();
            closed.GetProperty("locksReleased").GetInt32().Should().Be(1);
            closed.GetProperty("runState").GetString().Should().Be("Closed");
            closed.GetProperty("finalExportArtifactRef").GetString().Should().EndWith("fix-final.zip");

            // Criterion: FIX deleted, components survive, run Closed.
            SolutionExists(serviceClient, fix).Should().BeFalse("the FIX container is deleted after promotion");
            var entity = ((RetrieveEntityResponse)serviceClient.Execute(new RetrieveEntityRequest
            {
                LogicalName = table,
                EntityFilters = EntityFilters.Entity,
            })).EntityMetadata;
            entity.Should().NotBeNull("the components must SURVIVE the container deletion");
            Json(await CallOkAsync(client, "get_run_state", new() { ["runId"] = runId }))
                .GetProperty("state").GetString().Should().Be("Closed");
        }
        finally
        {
            TryDeleteSolution(serviceClient, release);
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

    private static bool SolutionExists(ServiceClient client, string uniqueName)
    {
        var query = new QueryExpression("solution")
        {
            ColumnSet = new ColumnSet("solutionid"),
            Criteria = { Conditions = { new ConditionExpression("uniquename", ConditionOperator.Equal, uniqueName) } },
        };
        return client.RetrieveMultiple(query).Entities.Count > 0;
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
