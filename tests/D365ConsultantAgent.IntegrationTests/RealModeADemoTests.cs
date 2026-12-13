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
using Microsoft.Xrm.Sdk;
using Microsoft.Xrm.Sdk.Messages;
using Microsoft.Xrm.Sdk.Query;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-204 acceptance criterion on the real Dev environment: the Mode A demo scenario
/// (docs/guide-mode-a.md §5) replayed end to end through the full MCP HTTP server, exactly as
/// a VS Code client would drive it — intake, locks, gate G1, FIX, column + view, dependency
/// check, Solution Checker, after snapshot, gate G2, scoped publish, lock release.
/// </summary>
[Collection("postgres")]
[Trait("Category", "RequiresDataverse")]
public class RealModeADemoTests : IAsyncLifetime
{
    private const string Tenant = "mode_a_demo";

    private readonly PostgresContainerFixture _fixture;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N"));
    private WebApplication? _app;
    private string _baseUrl = string.Empty;
    private DataverseConnectionOptions _options = null!;

    public RealModeADemoTests(PostgresContainerFixture fixture)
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
                Name = "Mode A demo",
                DefaultPublisher = "d365agenttest",
                AllowedPublishersJson = """["d365agenttest"]""",
            });
        }

        var repoPath = Path.Combine(_root, "customizations");
        Directory.CreateDirectory(repoPath);
        RunGit(repoPath, "init");

        _app = McpAppFactory.BuildHttpApp(
            [],
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
                ["D365ConsultantAgent:Artifacts:Root"] = Path.Combine(_root, "artifacts"),
                ["D365ConsultantAgent:Snapshots:RepoPath"] = repoPath,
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

    [Fact]
    public async Task Demo_ticket_new_column_and_view_from_intake_to_delivered_fix()
    {
        var suffix = Random.Shared.Next(1000, 9999).ToString();
        var workItem = $"WI{suffix}";
        var table = $"fft_dossier{suffix}";
        var column = "fft_reminderdelayint";
        var viewName = $"Dossiers relance 30j {suffix}";

        using var serviceClient = new ServiceClient(DataverseConnectionStringBuilder.Build(_options));
        serviceClient.IsReady.Should().BeTrue(serviceClient.LastError);
        EnsureTestPublisher(serviceClient);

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

        string? fix = null;
        try
        {
            // 1. Intake (Analyste): open the run for the ADO ticket.
            var run = await CallAsync(client, "start_run", new()
            {
                ["workItemId"] = workItem,
                ["runType"] = "evolution",
                ["summary"] = "Add a follow-up delay column and an overdue view on Dossier",
            });
            var runId = run.GetProperty("runId").GetString()!;
            run.GetProperty("state").GetString().Should().Be("Analysis");

            // 2. Locks on the components the ticket will touch (all-or-nothing).
            var locks = await CallAsync(client, "acquire_component_locks", new()
            {
                ["runId"] = runId,
                ["components"] = new object[]
                {
                    new { componentType = "table", componentId = table },
                    new { componentType = "column", componentId = $"{table}.{column}" },
                    new { componentType = "view", componentId = $"{table}.{viewName}" },
                },
            });
            locks.GetProperty("acquired").GetBoolean().Should().BeTrue();

            // 3. Gate G1: the human approves the exact plan JSON (hashed server-side).
            var plan = $$"""
                {"workItem":"{{workItem}}","steps":[
                {"op":"create_fix_solution","slug":"delai_relance"},
                {"op":"create_table","schemaName":"{{table}}"},
                {"op":"create_column","table":"{{table}}","schemaName":"{{column}}","type":"integer"},
                {"op":"create_view","table":"{{table}}","name":"{{viewName}}"}]}
                """;
            var planHash = PlanHash.Compute(plan);
            await CallAsync(client, "record_approval", new()
            {
                ["runId"] = runId,
                ["gate"] = "g1",
                ["planJson"] = plan,
                ["approvedBy"] = "consultant@esn.example",
            });

            // 4. FIX container under the whitelisted publisher.
            var created = await CallAsync(client, "create_fix_solution", new()
            {
                ["runId"] = runId,
                ["planHash"] = planHash,
                ["slug"] = "delai_relance",
            });
            fix = created.GetProperty("uniqueName").GetString()!;
            fix.Should().Contain(workItem).And.EndWith("delai_relance");

            // 5. Table (first component write → automatic Git "before" snapshot).
            await CallAsync(client, "create_table", new()
            {
                ["runId"] = runId,
                ["planHash"] = planHash,
                ["schemaName"] = table,
                ["displayName"] = $"FF Dossier {suffix}",
            });

            // 6. The ticket's column.
            await CallAsync(client, "create_column", new()
            {
                ["runId"] = runId,
                ["planHash"] = planHash,
                ["table"] = table,
                ["schemaName"] = column,
                ["displayName"] = "Delai de relance (jours)",
                ["type"] = "integer",
            });

            // 7. The ticket's view (layout built server-side from the columns).
            await CallAsync(client, "create_view", new()
            {
                ["runId"] = runId,
                ["planHash"] = planHash,
                ["table"] = table,
                ["name"] = viewName,
                ["columns"] = new[] { "fft_name", column },
            });

            // 8. The FIX must be exportable without missing dependencies.
            var deps = await CallAsync(client, "check_missing_dependencies", new() { ["runId"] = runId });
            deps.GetProperty("exportReady").GetBoolean().Should().BeTrue(deps.ToString());

            // 9. Quality gate: Solution Checker (critical/high would block the delivery).
            var check = await CallAsync(client, "run_solution_checker", new()
            {
                ["runId"] = runId,
                ["planHash"] = planHash,
            });
            check.GetProperty("blocking").GetBoolean().Should().BeFalse(check.ToString());

            // 10. "after" snapshot: the ticket's diff in the customizations repo.
            var after = await CallAsync(client, "unpack_to_git", new()
            {
                ["runId"] = runId,
                ["planHash"] = planHash,
                ["label"] = "after",
            });
            after.GetProperty("changed").GetBoolean().Should().BeTrue();

            // 11. Gate G2: the human approves the delivery summary.
            var delivery = $$"""{"workItem":"{{workItem}}","gate":"g2","solution":"{{fix}}","checker":"pass"}""";
            var deliveryHash = PlanHash.Compute(delivery);
            await CallAsync(client, "record_approval", new()
            {
                ["runId"] = runId,
                ["gate"] = "g2",
                ["planJson"] = delivery,
                ["approvedBy"] = "lead@esn.example",
            });

            // 12. Scoped publish of the FIX content (never global).
            var published = await CallAsync(client, "publish_customizations", new()
            {
                ["runId"] = runId,
                ["planHash"] = deliveryHash,
            });
            published.GetProperty("publishedTables").EnumerateArray()
                .Select(e => e.GetString()).Should().Contain(table);

            // 13. Ticket delivered — locks released.
            var released = await CallAsync(client, "release_locks", new() { ["runId"] = runId });
            released.GetProperty("released").GetInt32().Should().Be(3);

            // Evidence in the customizations repo: before (automatic) + after, diff shows the column.
            var ticketDir = Path.Combine(_root, "customizations", "tickets", workItem);
            Directory.Exists(Path.Combine(ticketDir, "before")).Should().BeTrue("the before snapshot is automatic");
            Directory.Exists(Path.Combine(ticketDir, "after")).Should().BeTrue();
            Directory.EnumerateFiles(Path.Combine(ticketDir, "after"), "*.xml", SearchOption.AllDirectories)
                .Any(f => File.ReadAllText(f).Contains(column, StringComparison.OrdinalIgnoreCase))
                .Should().BeTrue("the delivered FIX must contain the ticket's column");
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

    /// <summary>Calls a tool, asserts success, returns the parsed JSON payload.</summary>
    private static async Task<JsonElement> CallAsync(McpClient client, string tool, Dictionary<string, object?> args)
    {
        var result = await client.CallToolAsync(tool, args);
        var text = result.Content.OfType<TextContentBlock>().First().Text;
        result.IsError.Should().NotBe(true, because: $"{tool} must succeed but returned: {text}");
        return JsonDocument.Parse(text).RootElement;
    }

    /// <summary>Idempotent provisioning of the whitelisted test publisher on the environment.</summary>
    private static void EnsureTestPublisher(ServiceClient client)
    {
        var existing = client.RetrieveMultiple(new QueryExpression("publisher")
        {
            ColumnSet = new ColumnSet("publisherid"),
            Criteria = { Conditions = { new ConditionExpression("uniquename", ConditionOperator.Equal, "d365agenttest") } },
        }).Entities.FirstOrDefault();
        if (existing is null)
        {
            client.Create(new Entity("publisher")
            {
                ["uniquename"] = "d365agenttest",
                ["friendlyname"] = "D365ConsultantAgent Test",
                ["customizationprefix"] = "fft",
                ["customizationoptionvalueprefix"] = 78500,
            });
        }
    }

    private static void RunGit(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        p.WaitForExit();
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
}
