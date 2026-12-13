using System.Diagnostics;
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
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-502 acceptance criterion on the real Dev environment: a scaffolded plugin is built,
/// pushed with pac, its step is registered with filtering attributes and lands in the FIX.
/// Cleans up the step and the assembly afterwards.
/// </summary>
[Collection("postgres")]
[Trait("Category", "RequiresDataverse")]
public class RealPluginPipelineTests : IAsyncLifetime
{
    private const string Tenant = "real_plugins";

    private readonly PostgresContainerFixture _fixture;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N"));
    private string _repo = string.Empty;
    private WebApplication? _app;
    private string _baseUrl = string.Empty;
    private DataverseConnectionOptions _options = null!;

    public RealPluginPipelineTests(PostgresContainerFixture fixture)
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
                Name = "Plugins réel",
                DefaultPublisher = "d365agenttest",
                AllowedPublishersJson = """["d365agenttest"]""",
            });
        }

        _repo = Path.Combine(_root, "plugins-repo");
        Directory.CreateDirectory(_repo);
        RunGit("init");
        File.WriteAllText(Path.Combine(_repo, "README.md"), "# Plugins\n");
        RunGit("add", "-A");
        RunGit("-c", "user.name=T", "-c", "user.email=t@t", "commit", "-m", "init");

        _app = McpAppFactory.BuildHttpApp(
            [],
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
                ["D365ConsultantAgent:Artifacts:Root"] = Path.Combine(_root, "artifacts"),
                ["D365ConsultantAgent:Plugins:RepoPath"] = _repo,
                ["D365ConsultantAgent:Plugins:TemplatesPath"] = Path.Combine(AppContext.BaseDirectory, "templates", "plugin"),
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

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private void RunGit(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _repo, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        p.WaitForExit();
    }

    private static string Text(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().First().Text;

    private static JsonElement Json(CallToolResult result) => JsonDocument.Parse(Text(result)).RootElement;

    [Fact]
    public async Task Scaffold_build_push_and_register_on_the_real_environment()
    {
        var suffix = Random.Shared.Next(1000, 9999).ToString();
        var assembly = $"D365ConsultantAgent.Probe{suffix}";
        var className = $"AccountProbe{suffix}Plugin";
        var typeName = $"{assembly}.{className}";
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
            var plan = $$"""{"workItem":"WI{{suffix}}","steps":[{"op":"plugin"}]}""";
            var planHash = PlanHash.Compute(plan);
            var runId = Json(await CallOkAsync(client, "start_run", new()
            {
                ["workItemId"] = $"WI{suffix}", ["runType"] = "evolution", ["summary"] = "F-502 pipeline plugin",
            })).GetProperty("runId").GetString()!;
            await CallOkAsync(client, "record_approval", new()
            {
                ["runId"] = runId, ["gate"] = "g1", ["planJson"] = plan, ["approvedBy"] = "consultant@esn.example",
            });
            fix = Json(await CallOkAsync(client, "create_fix_solution", new()
            {
                ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "plugin_e2e",
            })).GetProperty("uniqueName").GetString()!;

            await CallOkAsync(client, "create_plugin_branch", new() { ["runId"] = runId, ["planHash"] = planHash });
            var scaffold = Json(await CallOkAsync(client, "scaffold_plugin", new()
            {
                ["runId"] = runId, ["planHash"] = planHash,
                ["projectDirectory"] = $"src/{assembly}", ["assemblyName"] = assembly,
                ["namespace"] = assembly, ["className"] = className,
                ["table"] = "account", ["message"] = "Update",
                ["description"] = "Sonde F-502.",
            }));
            var projectPath = scaffold.GetProperty("projectPath").GetString()!;

            // Build: the generated project must really compile (net462).
            var build = Json(await CallOkAsync(client, "build_plugin", new()
            {
                ["runId"] = runId, ["planHash"] = planHash, ["projectPath"] = projectPath,
            }));
            build.GetProperty("succeeded").GetBoolean().Should().BeTrue(
                "the scaffolded project must compile: " + build.GetProperty("output").GetString());

            // Push to the environment.
            var deployed = Json(await CallOkAsync(client, "deploy_plugin", new()
            {
                ["runId"] = runId, ["planHash"] = planHash, ["projectPath"] = projectPath,
                ["pluginTypeNames"] = new[] { typeName },
            }));
            deployed.GetProperty("succeeded").GetBoolean().Should().BeTrue(
                deployed.GetProperty("message").GetString());

            // Register the step with filtering attributes, and check the coded refusal first.
            var noFilter = await client.CallToolAsync("register_step", new Dictionary<string, object?>
            {
                ["runId"] = runId, ["planHash"] = planHash,
                ["pluginTypeName"] = typeName, ["message"] = "Update", ["table"] = "account",
            });
            noFilter.IsError.Should().BeTrue("an Update step without filtering attributes is refused");

            var registered = Json(await CallOkAsync(client, "register_step", new()
            {
                ["runId"] = runId, ["planHash"] = planHash,
                ["pluginTypeName"] = typeName, ["message"] = "Update", ["table"] = "account",
                ["filteringAttributes"] = new[] { "telephone1" },
                ["stage"] = "PreOperation",
            }));
            var stepId = Guid.Parse(registered.GetProperty("stepId").GetString()!);

            // The step exists in the environment with its filter, and joined the FIX.
            var step = serviceClient.Retrieve("sdkmessageprocessingstep", stepId,
                new ColumnSet("name", "filteringattributes", "stage", "mode"));
            step.GetAttributeValue<string>("filteringattributes").Should().Contain("telephone1");
            step.GetAttributeValue<Microsoft.Xrm.Sdk.OptionSetValue>("stage").Value.Should().Be(20, "PreOperation");

            using var gateway = new ServiceClientDataverseGateway(_options);
            (await gateway.GetSolutionComponentsAsync(fix))
                .Should().Contain(c => c.ComponentType == 92 && c.ObjectId == stepId, "the step ships in the FIX");
        }
        finally
        {
            TryDelete(serviceClient, "sdkmessageprocessingstep", "name", $"%{className}%", like: true);
            TryDelete(serviceClient, "pluginassembly", "name", assembly);
            TryDelete(serviceClient, "solution", "uniquename", fix);
        }
    }

    private static void TryDelete(ServiceClient client, string entity, string attribute, string? value, bool like = false)
    {
        if (value is null)
        {
            return;
        }

        try
        {
            var query = new QueryExpression(entity) { ColumnSet = new ColumnSet($"{entity}id") };
            query.Criteria.AddCondition(attribute, like ? ConditionOperator.Like : ConditionOperator.Equal, value);
            foreach (var record in client.RetrieveMultiple(query).Entities)
            {
                client.Delete(entity, record.Id);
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
