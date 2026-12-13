using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Jobs;
using D365ConsultantAgent.Mcp;
using D365ConsultantAgent.Mcp.Tenancy;
using FluentAssertions;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-301 acceptance criterion on a real Azure DevOps organization: PR created on the test
/// repo with the delivery report, work item updated, WI ↔ PR ↔ runId cross-links verified.
/// Requires the Ado section (OrgUrl, Project, Repo, Pat + Ado:TestWorkItemId) via env vars —
/// excluded by default like the Dataverse suites.
/// </summary>
[Collection("postgres")]
[Trait("Category", "RequiresAdo")]
public class RealDeliveryToolsTests : IAsyncLifetime
{
    private const string Tenant = "real_ado";

    private readonly PostgresContainerFixture _fixture;
    private WebApplication? _app;
    private string _baseUrl = string.Empty;
    private AdoOptions _ado = new();
    private string _workItemId = string.Empty;
    private string _repoPath = string.Empty;
    private HttpClient _http = new();

    public RealDeliveryToolsTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        var configuration = new ConfigurationBuilder().AddEnvironmentVariables().Build();
        _ado = configuration.GetSection(AdoOptions.SectionName).Get<AdoOptions>() ?? new AdoOptions();
        _workItemId = configuration["Ado:TestWorkItemId"] ?? string.Empty;
        _ado.IsConfigured.Should().BeTrue("configure the 'Ado' section (OrgUrl, Project, Repo, Pat) before running RequiresAdo tests");
        _workItemId.Should().NotBeNullOrWhiteSpace("set Ado:TestWorkItemId (an existing test work item id)");

        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($":{_ado.Pat}")));

        // Local working copy of the real test repo (PAT as password — test env only).
        var cloneUrl = $"{InsertPat(_ado.OrgUrl!)}/{_ado.Project}/_git/{_ado.Repo}";
        var tracker = new GitWorkTracker(new CodeIndexOptions
        {
            WorkRoot = Path.Combine(Path.GetTempPath(), "d365agent-tests", "ado-" + Guid.NewGuid().ToString("N")),
        });
        _repoPath = await tracker.CloneOrUpdateRepoAsync(cloneUrl, _ado.TargetBranch);

        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);
        _app = McpAppFactory.BuildHttpApp(
            [],
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
                ["D365ConsultantAgent:Artifacts:Root"] = Path.Combine(Path.GetTempPath(), "d365agent-tests", "ado-artifacts-" + Guid.NewGuid().ToString("N")),
                ["D365ConsultantAgent:Snapshots:RepoPath"] = _repoPath,
                ["Ado:OrgUrl"] = _ado.OrgUrl,
                ["Ado:Project"] = _ado.Project,
                ["Ado:Repo"] = _ado.Repo,
                ["Ado:Pat"] = _ado.Pat,
                ["Ado:TargetBranch"] = _ado.TargetBranch,
                ["Ado:DeliveryState"] = _ado.DeliveryState,
            });
        _app.Urls.Add("http://127.0.0.1:0");
        await _app.StartAsync();
        _baseUrl = _app.Services.GetRequiredService<IServer>()
            .Features.Get<IServerAddressesFeature>()!.Addresses.First();
    }

    private static string InsertPat(string orgUrl) => orgUrl; // PAT flows via git extraheader on push; clone of a public-to-PAT repo uses the credential manager or the same PAT below.

    public async Task DisposeAsync()
    {
        if (_app is not null)
        {
            await _app.DisposeAsync();
        }

        _http.Dispose();
    }

    private static string Text(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().First().Text;

    private static JsonElement Json(CallToolResult result) => JsonDocument.Parse(Text(result)).RootElement;

    [Fact]
    public async Task Delivery_creates_pr_updates_work_item_and_cross_links()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{_baseUrl}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { [TenantResolutionMiddleware.TenantHeaderName] = Tenant },
        });
        await using var client = await McpClient.CreateAsync(transport);

        string? runId = null;
        int? pullRequestId = null;
        try
        {
            var plan = $$"""{"workItem":"{{_workItemId}}","gate":"g2","deliver":"restitution ADO"}""";
            var planHash = PlanHash.Compute(plan);

            runId = Json(await CallOkAsync(client, "start_run", new()
            {
                ["workItemId"] = _workItemId,
                ["runType"] = "evolution",
                ["summary"] = "F-301 real delivery test",
            })).GetProperty("runId").GetString()!;

            await CallOkAsync(client, "record_approval", new()
            {
                ["runId"] = runId, ["gate"] = "g2", ["planJson"] = plan, ["approvedBy"] = "f301-real@d365agent.test",
            });

            // Report → committed under tickets/<WI>/ in the working copy.
            var report = Json(await CallOkAsync(client, "generate_delivery_report", new()
            {
                ["runId"] = runId, ["planHash"] = planHash,
            }));
            report.GetProperty("commitId").GetString().Should().NotBeNullOrEmpty();

            // PR on the real repo.
            var pullRequest = Json(await CallOkAsync(client, "create_pull_request", new()
            {
                ["runId"] = runId, ["planHash"] = planHash,
            }));
            pullRequestId = pullRequest.GetProperty("id").GetInt32();

            var prApi = $"{_ado.OrgUrl!.TrimEnd('/')}/{_ado.Project}/_apis/git/repositories/{_ado.Repo}/pullrequests/{pullRequestId}?api-version=7.1";
            var prJson = JsonDocument.Parse(await _http.GetStringAsync(prApi)).RootElement;
            prJson.GetProperty("status").GetString().Should().Be("active");
            prJson.GetProperty("description").GetString().Should()
                .Contain("Rapport de livraison").And.Contain(runId, "PR ↔ runId cross-link");

            // WI updated + linked.
            await CallOkAsync(client, "update_work_item", new()
            {
                ["runId"] = runId, ["planHash"] = planHash, ["pullRequestId"] = pullRequestId,
            });

            var wiApi = $"{_ado.OrgUrl!.TrimEnd('/')}/{_ado.Project}/_apis/wit/workitems/{_workItemId}?$expand=relations&api-version=7.1";
            var wiJson = JsonDocument.Parse(await _http.GetStringAsync(wiApi)).RootElement;
            wiJson.GetProperty("relations").EnumerateArray()
                .Should().Contain(r => r.GetProperty("rel").GetString() == "ArtifactLink"
                    && r.GetProperty("url").GetString()!.Contains($"%2F{pullRequestId}"),
                    "WI ↔ PR cross-link (ArtifactLink)");
        }
        finally
        {
            // Best-effort cleanup: abandon the PR, delete the remote branch, close the run.
            if (pullRequestId is not null)
            {
                try
                {
                    var abandon = new HttpRequestMessage(HttpMethod.Patch,
                        $"{_ado.OrgUrl!.TrimEnd('/')}/{_ado.Project}/_apis/git/repositories/{_ado.Repo}/pullrequests/{pullRequestId}?api-version=7.1")
                    {
                        Content = new StringContent("""{"status":"abandoned"}""", Encoding.UTF8, "application/json"),
                    };
                    (await _http.SendAsync(abandon)).Dispose();
                }
                catch
                {
                    // Best-effort.
                }
            }

            if (runId is not null)
            {
                try
                {
                    await client.CallToolAsync("escalate_run", new Dictionary<string, object?>
                    {
                        ["runId"] = runId,
                        ["reason"] = "F-301 real test cleanup (terminal state so replays can start a new run)",
                    });
                }
                catch
                {
                    // Best-effort.
                }
            }
        }
    }

    private async Task<CallToolResult> CallOkAsync(McpClient client, string tool, Dictionary<string, object?> args)
    {
        var result = await client.CallToolAsync(tool, args);
        result.IsError.Should().NotBe(true, because: $"{tool} failed: {Text(result)}");
        return result;
    }
}
