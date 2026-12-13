using System.Text.Json;
using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.ControlPlane.Repositories;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Jobs;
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
/// F-301 over MCP HTTP: the three restitution tools sit behind the I2 gate, orchestrate the
/// ticket branch + report + PR + work item update, and leave journal + usage rows.
/// </summary>
[Collection("postgres")]
public class DeliveryToolsMcpTests : IAsyncLifetime
{
    private sealed class StubReports : IDeliveryReportService
    {
        public int Generated { get; private set; }

        public Task<DeliveryReport> GenerateAsync(Guid runId, CancellationToken ct = default)
        {
            Generated++;
            return Task.FromResult(new DeliveryReport(
                "WI-9800", "# Rapport de livraison — WI-9800", "tenant/WI-9800/run/delivery-report.md",
                "tickets/WI-9800/delivery-report.md", "abc123"));
        }
    }

    private sealed class StubWorkTracker : IWorkTracker
    {
        public WorkTrackerPullRequestSpec? PullRequest { get; private set; }

        /// <summary>Toutes les PR demandees, dans l'ordre : la livraison, puis le code (#97).</summary>
        public List<WorkTrackerPullRequestSpec> PullRequests { get; } = [];

        public WorkTrackerWorkItemSpec? WorkItem { get; private set; }

        public Task<string> CloneOrUpdateRepoAsync(string repoUrl, string? branch = null, bool discardLocalChanges = true, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<IReadOnlyList<RepositoryFile>> ReadRepositoryFilesAsync(string repo, string branch, IReadOnlyCollection<string> extensions, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RepositoryFile>>([]);

        public Task<WorkTrackerPullRequest> CreatePullRequestAsync(WorkTrackerPullRequestSpec spec, CancellationToken ct = default)
        {
            PullRequest = spec;
            PullRequests.Add(spec);
            // La PR de CODE se reconnait a sa branche — renommee `code/` par #133.
            var id = spec.SourceBranch.StartsWith(TicketBranch.Prefix + "/", StringComparison.Ordinal) ? 43 : 42;
            return Task.FromResult(new WorkTrackerPullRequest(id, $"https://dev.azure.com/x/pr/{id}", spec.SourceBranch, true));
        }

        public Task<WorkTrackerWorkItemUpdate> UpdateWorkItemAsync(WorkTrackerWorkItemSpec spec, CancellationToken ct = default)
        {
            WorkItem = spec;
            return Task.FromResult(new WorkTrackerWorkItemUpdate(spec.WorkItemId, spec.State, spec.PullRequestId is not null));
        }

        public Task<WorkTrackerWorkItem?> GetWorkItemAsync(string workItemId, CancellationToken ct = default) =>
            Task.FromResult<WorkTrackerWorkItem?>(new WorkTrackerWorkItem(workItemId, "Active", "Issue", "Stub", "Stub body"));

        public WorkTrackerNewWorkItem? Cree { get; private set; }

        public Task<WorkTrackerCreatedWorkItem> CreateWorkItemAsync(WorkTrackerNewWorkItem spec, CancellationToken ct = default)
        {
            Cree = spec;
            return Task.FromResult(new WorkTrackerCreatedWorkItem(
                "210", spec.Type, "To Do", "https://dev.azure.com/x/_workitems/edit/210"));
        }
    }

    private sealed class StubGit : IGitSnapshotWriter
    {
        public List<string> Branches { get; } = [];

        public Task<GitCommitResult> CommitAsync(string r, string p, string m, CancellationToken ct = default) =>
            Task.FromResult(new GitCommitResult("abc", true));

        public Task CheckoutBranchAsync(string repoPath, string branch, CancellationToken ct = default)
        {
            Branches.Add(branch);
            return Task.CompletedTask;
        }

    public Task<string?> TryPushAsync(string repoPath, string branch, CancellationToken ct = default) =>
        Task.FromResult<string?>(null);

    public Task CheckoutTicketBranchAsync(string repoPath, string branch, CancellationToken ct = default) =>
        CheckoutBranchAsync(repoPath, branch, ct);
    }

    private const string Tenant = "mcp_delivery";
    private const string Plan = """{"workItem":"WI-9800","steps":[{"op":"deliver"}]}""";

    private readonly PostgresContainerFixture _fixture;
    private readonly StubReports _reports = new();
    private readonly StubWorkTracker _workTracker = new();
    private readonly StubGit _git = new();
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public DeliveryToolsMcpTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);

        _app = McpAppFactory.BuildHttpApp(
            [],
            new Dictionary<string, string?>
            {
                ["ConnectionStrings:ControlPlane"] = _fixture.ConnectionString,
                ["D365ConsultantAgent:Snapshots:RepoPath"] = "C:/fake-repo",
                ["Ado:DeliveryState"] = "Doing",
                ["Ado:TargetBranch"] = "main",
            },
            services =>
            {
                services.AddSingleton<IDeliveryReportService>(_reports);
                services.AddSingleton<IWorkTracker>(_workTracker);
                services.AddSingleton<IGitSnapshotWriter>(_git);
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

    private ControlPlaneDbContext CreateDb() =>
        new(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, Tenant));

    private static string Text(CallToolResult result) =>
        result.Content.OfType<TextContentBlock>().First().Text;

    [Fact]
    public async Task L_etat_du_run_AVANCE_avec_ce_qui_se_passe_reellement()
    {
        // #47. Mesure sur le ticket 200 : plan approuve, code deploye, checker passe, PR ouvertes
        // — et get_run_state repondait toujours « Analysis ». La machine a etats etait modelisee et
        // inerte : seules la cloture et l'escalade l'appelaient.
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{_baseUrl}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { [TenantResolutionMiddleware.TenantHeaderName] = Tenant },
        });
        await using var client = await McpClient.CreateAsync(transport);

        var runId = JsonDocument.Parse(Text(await client.CallToolAsync("start_run", new Dictionary<string, object?>
        {
            ["workItemId"] = "WI-9803",
        }))).RootElement.GetProperty("runId").GetString()!;

        async Task<string> Etat() => JsonDocument.Parse(Text(await client.CallToolAsync(
            "get_run_state", new Dictionary<string, object?> { ["runId"] = runId })))
            .RootElement.GetProperty("state").GetString()!;

        (await Etat()).Should().Be("Analysis", "un run commence par l'analyse");

        await client.CallToolAsync("record_approval", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["gate"] = "g1", ["planJson"] = Plan, ["approvedBy"] = "lead@consultancy.example",
        });

        (await Etat()).Should().Be("Implementation",
            "le G1 est le moment ou un humain ouvre l'implementation — l'etat doit le dire");

        await client.CallToolAsync("record_approval", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["gate"] = "g2", ["planJson"] = Plan, ["approvedBy"] = "lead@consultancy.example",
        });

        (await Etat()).Should().Be("AwaitingG2",
            "et le G2 ouvre la livraison, sans franchir la cloture qui suit la promotion");
    }

    [Fact]
    public async Task Creer_un_work_item_exige_un_plan_approuve_et_rattache_le_ticket_d_origine()
    {
        // #100. Ce que la TMA produit en chemin — une anomalie trouvee en faisant autre chose, un
        // reste-a-faire assume — n'avait nulle part ou aller : l'agent ne pouvait que le DIRE dans
        // le chat, donc le perdre. Le tool est derriere la gate comme toute ecriture.
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{_baseUrl}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { [TenantResolutionMiddleware.TenantHeaderName] = Tenant },
        });
        await using var client = await McpClient.CreateAsync(transport);

        var runId = JsonDocument.Parse(Text(await client.CallToolAsync("start_run", new Dictionary<string, object?>
        {
            ["workItemId"] = "WI-9802",
        }))).RootElement.GetProperty("runId").GetString()!;
        var planHash = PlanHash.Compute(Plan);

        var refuse = await client.CallToolAsync("create_work_item", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["title"] = "Sans approbation", ["description"] = "Doit etre refuse",
        });
        refuse.IsError.Should().BeTrue("creer un ticket chez le client est une ecriture");
        _workTracker.Cree.Should().BeNull();

        await client.CallToolAsync("record_approval", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["gate"] = "g1", ["planJson"] = Plan, ["approvedBy"] = "lead@consultancy.example",
        });

        var cree = await client.CallToolAsync("create_work_item", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["title"] = "Fusionner la PR du ticket precedent",
            ["description"] = "Constate en livrant.",
        });

        cree.IsError.Should().NotBe(true, because: Text(cree));
        var resultat = JsonDocument.Parse(Text(cree)).RootElement;
        resultat.GetProperty("state").GetString().Should().Be("To Do");
        _workTracker.Cree!.Type.Should().Be("Issue", "type par defaut du processus le plus courant");
        _workTracker.Cree.RelatedToWorkItemId.Should().Be("WI-9802",
            "sans ce lien, le ticket arrive dans le backlog sans qu'on sache d'ou il sort");

        await using var db = CreateDb();
        var journal = await new ActionLogStore(db).GetByRunAsync(Guid.Parse(runId));
        journal.Should().Contain(e => e.ToolName == "create_work_item" && e.Outcome == ActionOutcome.Success);
    }

    [Fact]
    public async Task Le_code_du_client_obtient_SA_pull_request_de_revue()
    {
        // #97. La PR de livraison porte l'export de solution et le rapport ; le C# du plugin, lui,
        // vit sur `code/<WI>` du depot de code. Sans cette seconde revue, le seul livrable que
        // l'environnement executera vraiment n'a personne pour le relire — c'est ainsi qu'un fichier
        // de 6 912 caracteres sur une ligne est parti chez un client (#96).
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{_baseUrl}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { [TenantResolutionMiddleware.TenantHeaderName] = Tenant },
        });
        await using var client = await McpClient.CreateAsync(transport);

        var runId = JsonDocument.Parse(Text(await client.CallToolAsync("start_run", new Dictionary<string, object?>
        {
            ["workItemId"] = "WI-9801",
        }))).RootElement.GetProperty("runId").GetString()!;
        var planHash = PlanHash.Compute(Plan);

        await client.CallToolAsync("record_approval", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["gate"] = "g2", ["planJson"] = Plan, ["approvedBy"] = "lead@consultancy.example",
        });

        // Ce que le run a fait du code est dans le JOURNAL : c'est lui qui dit quel depot a ete
        // touche, sans qu'on ait a le redemander a l'agent au moment de livrer.
        await using (var seed = CreateDb())
        {
            await new ActionLogStore(seed).AppendAsync(new ActionLogEntry
            {
                RunId = Guid.Parse(runId),
                WorkItemId = "WI-9801",
                ToolName = "create_plugin_branch",
                Outcome = ActionOutcome.Success,
                PayloadJson = """{"Repo":"D365ConsultantAgentTest2","Branch":"plugins/WI-9801","Created":true}""",
            });
        }

        var pullRequest = await client.CallToolAsync("create_pull_request", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
        });

        pullRequest.IsError.Should().NotBe(true, because: Text(pullRequest));
        var pr = JsonDocument.Parse(Text(pullRequest)).RootElement;
        pr.GetProperty("review").GetProperty("id").GetInt32().Should().Be(42);
        pr.GetProperty("code").GetProperty("id").GetInt32().Should().Be(43);
        pr.GetProperty("codeRepo").GetString().Should().Be("D365ConsultantAgentTest2");

        var revueDuCode = _workTracker.PullRequests.Should().HaveCount(2).And.Subject.Last();
        revueDuCode.SourceBranch.Should().Be("code/WI-9801");
        revueDuCode.Repo.Should().Be("D365ConsultantAgentTest2", "la revue du code vise le depot du code");
        revueDuCode.RepoPath.Should().BeEmpty("la branche est deja poussee : rien a pousser ici");
        revueDuCode.TargetBranch.Should().BeEmpty("la branche par defaut du depot de code se resout cote tracker");
        revueDuCode.Description.Should().Contain("Rapport de livraison");

        // Et le ticket doit pouvoir atteindre les DEUX revues.
        await client.CallToolAsync("update_work_item", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["pullRequestId"] = 42,
        });

        _workTracker.WorkItem!.PullRequestId.Should().Be(42);
        _workTracker.WorkItem.PullRequests.Should().ContainSingle()
            .Which.Should().Be(new WorkTrackerPullRequestLink(43, "D365ConsultantAgentTest2"),
                "la PR du code est retrouvee dans le journal, pas redemandee a l'agent");
    }

    [Fact]
    public async Task Delivery_tools_are_gated_orchestrate_and_journal()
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
            ["workItemId"] = "WI-9800",
        }))).RootElement.GetProperty("runId").GetString()!;
        var planHash = PlanHash.Compute(Plan);

        // I2: refused without approval.
        var gated = await client.CallToolAsync("generate_delivery_report", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
        });
        gated.IsError.Should().BeTrue("delivery tools are write tools behind the gate");

        await client.CallToolAsync("record_approval", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["gate"] = "g2", ["planJson"] = Plan, ["approvedBy"] = "lead@consultancy.example",
        });

        // Report.
        var report = await client.CallToolAsync("generate_delivery_report", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
        });
        report.IsError.Should().NotBe(true, because: Text(report));
        JsonDocument.Parse(Text(report)).RootElement.GetProperty("artifactRef").GetString()
            .Should().EndWith("delivery-report.md");

        // Pull request: ticket branch checked out, report as description, cross-refs included.
        var pullRequest = await client.CallToolAsync("create_pull_request", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
        });
        pullRequest.IsError.Should().NotBe(true, because: Text(pullRequest));
        var pr = JsonDocument.Parse(Text(pullRequest)).RootElement;
        pr.GetProperty("review").GetProperty("id").GetInt32().Should().Be(42);
        pr.TryGetProperty("code", out _).Should().BeFalse(
            "ce run n'a touche aucun depot de code : lui inventer une pull request vide serait pire (#97)");
        _workTracker.PullRequests.Should().ContainSingle("une seule revue quand il n'y a pas de code");
        _git.Branches.Should().Contain("fix/WI-9800");
        _workTracker.PullRequest!.SourceBranch.Should().Be("fix/WI-9800");
        _workTracker.PullRequest.TargetBranch.Should().Be("main");
        _workTracker.PullRequest.Description.Should().Contain("Rapport de livraison").And.Contain(runId);

        // Work item: default state from Ado:DeliveryState, PR linked, run referenced.
        var workItem = await client.CallToolAsync("update_work_item", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["pullRequestId"] = 42,
        });
        workItem.IsError.Should().NotBe(true, because: Text(workItem));
        _workTracker.WorkItem!.State.Should().Be("Doing", "Ado:DeliveryState is the default");
        _workTracker.WorkItem.PullRequestId.Should().Be(42);
        _workTracker.WorkItem.Comment.Should().Contain(runId).And.Contain("#42");

        // Journal + usage (I5).
        await using var db = CreateDb();
        var journal = await new ActionLogStore(db).GetByRunAsync(Guid.Parse(runId));
        journal.Should().Contain(e => e.ToolName == "generate_delivery_report" && e.Outcome == ActionOutcome.Success);
        journal.Should().Contain(e => e.ToolName == "create_pull_request" && e.Outcome == ActionOutcome.Success);
        journal.Should().Contain(e => e.ToolName == "update_work_item" && e.Outcome == ActionOutcome.Success);
    }
}
