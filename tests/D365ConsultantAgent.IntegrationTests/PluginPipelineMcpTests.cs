using System.Diagnostics;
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
/// F-502 acceptance criterion (local half): through the MCP server and a REAL git working copy,
/// the pipeline creates the ticket branch, scaffolds a conforming plugin, commits business
/// logic, then really compiles it with dotnet — the generated project must build. Registration
/// against a real environment is covered by RealPluginStepTests.
/// </summary>
[Collection("postgres")]
public class PluginPipelineMcpTests : IAsyncLifetime
{
    private sealed class StubGateway : DataverseGatewayStubBase
    {
        public DataversePluginStepSpec? Registered { get; private set; }

        public List<DataversePluginRegistration> Registrations { get; } = [];

        public (string? Assembly, string? Table, bool IncludeManaged)? LastListCall { get; private set; }

        public override Task<IReadOnlyList<DataversePluginRegistration>> ListPluginRegistrationsAsync(
            string? assemblyName = null, string? tableLogicalName = null, bool includeManaged = false, CancellationToken ct = default)
        {
            LastListCall = (assemblyName, tableLogicalName, includeManaged);
            return Task.FromResult<IReadOnlyList<DataversePluginRegistration>>(Registrations);
        }

        public PluginTraceQuery? LastTraceQuery { get; private set; }

        public DataversePluginTraceReport TraceReport { get; set; } =
            new(PluginTraceSetting.All, []);

        public override Task<DataversePluginTraceReport> ReadPluginTracesAsync(
            PluginTraceQuery query, CancellationToken ct = default)
        {
            LastTraceQuery = query;
            return Task.FromResult(TraceReport);
        }

        public override Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DataversePublisher>>(
                [new DataversePublisher(Guid.NewGuid(), "d365agenttest", "D365ConsultantAgent Test", "cts", false)]);

        public override Task<Guid> CreateSolutionAsync(DataverseSolutionSpec spec, CancellationToken ct = default) =>
            Task.FromResult(Guid.NewGuid());

        public override Task<DataverseTableInfo> GetTableInfoAsync(string table, CancellationToken ct = default) =>
            Task.FromResult(new DataverseTableInfo(table, 1, "accountid", ["name", "telephone1"]));

        public override Task<Guid> RegisterPluginStepAsync(DataversePluginStepSpec spec, CancellationToken ct = default)
        {
            Registered = spec;
            return Task.FromResult(Guid.NewGuid());
        }

        public override Task AddSolutionComponentAsync(string s, int t, Guid c, bool a, bool d, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private const string Tenant = "mcp_plugins";
    private const string Plan = """{"workItem":"WI-502","steps":[{"op":"plugin_pipeline"}]}""";

    private readonly PostgresContainerFixture _fixture;
    private readonly StubGateway _gateway = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N"));
    private string _repo = string.Empty;
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public PluginPipelineMcpTests(PostgresContainerFixture fixture)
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
                Name = "Plugins",
                DefaultPublisher = "d365agenttest",
                AllowedPublishersJson = """["d365agenttest"]""",
            });
        }

        // Real git working copy: the pipeline branches and commits into it for real.
        _repo = Path.Combine(_root, "plugins-repo");
        Directory.CreateDirectory(_repo);
        RunGit("init");
        File.WriteAllText(Path.Combine(_repo, "README.md"), "# Plugins client\n");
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

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup (git holds transient locks on Windows).
        }
    }

    private ControlPlaneDbContext CreateDb() =>
        new(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, Tenant));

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
    public async Task Branch_scaffold_commit_and_a_real_build()
    {
        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{_baseUrl}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { [TenantResolutionMiddleware.TenantHeaderName] = Tenant },
        });
        await using var client = await McpClient.CreateAsync(transport);

        var runId = Json(await CallOkAsync(client, "start_run", new() { ["workItemId"] = "WI-502" }))
            .GetProperty("runId").GetString()!;
        var planHash = PlanHash.Compute(Plan);

        // I2 gate covers the pipeline tools.
        var gated = await client.CallToolAsync("create_plugin_branch", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
        });
        gated.IsError.Should().BeTrue("the pipeline tools are write tools behind the gate");

        await CallOkAsync(client, "record_approval", new()
        {
            ["runId"] = runId, ["gate"] = "g1", ["planJson"] = Plan, ["approvedBy"] = "consultant@consultancy.example",
        });
        await CallOkAsync(client, "create_fix_solution", new()
        {
            ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "plugin_pipeline",
        });

        // 1. Ticket branch in the real repository.
        var branch = Json(await CallOkAsync(client, "create_plugin_branch", new()
        {
            ["runId"] = runId, ["planHash"] = planHash,
        }));
        branch.GetProperty("branch").GetString().Should().Be("code/WI-502");

        // 2. Scaffolding: the conforming project lands and is committed.
        var scaffold = Json(await CallOkAsync(client, "scaffold_plugin", new()
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["projectDirectory"] = "src/Acme.Plugins",
            ["assemblyName"] = "Acme.Plugins",
            ["namespace"] = "Acme.Plugins",
            ["table"] = "account",
            ["message"] = "Create",
            ["objectiveName"] = "DefaultAccountName",
            ["description"] = "Initialise le compte à la création.",
        }));
        var projectPath = scaffold.GetProperty("projectPath").GetString()!;
        scaffold.GetProperty("commitId").GetString().Should().NotBeNullOrEmpty();

        var csprojRaw = await File.ReadAllTextAsync(Path.Combine(_repo, "src", "Acme.Plugins", "Acme.Plugins.csproj"));
        // The template's comments explain why ILMerge and packages.config are banned, so the
        // assertions look at the project CONTENT, comments stripped.
        var csproj = System.Text.RegularExpressions.Regex.Replace(csprojRaw, "<!--.*?-->", string.Empty,
            System.Text.RegularExpressions.RegexOptions.Singleline);
        csproj.Should().Contain("Microsoft.NET.Sdk", "SDK-style is required for plugin packages")
            .And.Contain("net462")
            .And.NotContain("packages.config")
            .And.NotContain("ILMerge", "dependencies ship through the plugin package, never merged");
        csprojRaw.Should().Contain("Microsoft.CrmSdk.CoreAssemblies");
        // La structure du client : un dossier par table, une classe par message+stade, un fichier
        // par objectif. Le nom de la classe d'étape n'est jamais fourni — il se DÉDUIT du message et
        // du stade, et c'est ce qui permet à register_step de refuser un enregistrement incohérent.
        scaffold.GetProperty("stepClassName").GetString().Should().Be("PostCreate");
        scaffold.GetProperty("handlerRegistered").GetBoolean().Should().BeTrue();

        var etape = await File.ReadAllTextAsync(Path.Combine(_repo, "src", "Acme.Plugins", "account", "PostCreate.cs"));
        etape.Should().Contain(": PluginBase")
            .And.Contain("new DefaultAccountName(context).Execute();", "l'étape appelle ses objectifs")
            .And.NotContain("Retrieve", "aucune règle métier ne vit dans une classe d'étape");

        // Ce qu'un junior lit en ouvrant l'étape : une poignée de lignes, et la première dit ce qui
        // se passe. Le seuil n'est pas cosmétique — une classe d'étape qui grossit est le signe que
        // du métier s'y est glissé.
        etape.Split('\n').Count(l => l.TrimStart().Length > 0 && !l.TrimStart().StartsWith("///"))
            .Should().BeLessThan(15, "une classe d'étape aiguille, elle ne calcule pas");

        var objectif = Path.Combine(_repo, "src", "Acme.Plugins", "Services", "account", "DefaultAccountName.cs");
        (await File.ReadAllTextAsync(objectif)).Should().Contain("public class DefaultAccountName")
            .And.Contain("PluginContext context");

        File.Exists(Path.Combine(_repo, "src", "Acme.Plugins", "PluginBase.cs")).Should().BeTrue();

        // #91 : la solution, à la racine, au format .slnx. Sans elle, le consultant qui clone le
        // dépôt de son client ouvre des dossiers dans Visual Studio — pas d'Explorateur de tests,
        // pas de F5. C'est le premier écran qu'il voit de l'outil.
        var sln = Path.Combine(_repo, "Acme.Plugins.slnx");
        File.Exists(sln).Should().BeTrue();
        (await File.ReadAllTextAsync(sln)).Should().Contain("src/Acme.Plugins/Acme.Plugins.csproj",
            "la solution doit référencer le projet, pas seulement exister");

        // Un SECOND objectif sur la même étape rejoint sa liste : une étape, deux objectifs — et non
        // deux étapes. C'est ce cas qui décide si la structure tient dans trois ans.
        var second = Json(await CallOkAsync(client, "scaffold_plugin", new()
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["projectDirectory"] = "src/Acme.Plugins",
            ["assemblyName"] = "Acme.Plugins",
            ["namespace"] = "Acme.Plugins",
            ["table"] = "account",
            ["message"] = "Create",
            ["objectiveName"] = "StampOrigin",
        }));
        second.GetProperty("handlerRegistered").GetBoolean().Should().BeTrue();

        var etapeApres = await File.ReadAllTextAsync(Path.Combine(_repo, "src", "Acme.Plugins", "account", "PostCreate.cs"));
        etapeApres.Should().Contain("new DefaultAccountName(context).Execute();")
            .And.Contain("new StampOrigin(context).Execute();");

        Directory.GetFiles(Path.Combine(_repo, "src", "Acme.Plugins", "account")).Should().ContainSingle(
            "deux objectifs sur le MÊME message, UNE étape — sinon on retombe sur dix invocations du "
            + "pipeline en trois ans");

        // Le MÊME objectif sur un SECOND message : un recalcul vaut à la création comme à la
        // modification, et c'est le cas le plus banal en TMA. La version précédente refusait ici —
        // « l'objectif existe déjà » — avant même de regarder l'étape, donc le second message
        // n'était pas scaffoldable. Trouvé le 10/08/2026 en jouant #199. Une étape de plus est ici
        // la bonne réponse : PostCreate et PostUpdate sont deux points d'entrée du pipeline, pas
        // deux façons de faire la même chose.
        var objectifAvant = await File.ReadAllTextAsync(objectif);
        var surUpdate = Json(await CallOkAsync(client, "scaffold_plugin", new()
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["projectDirectory"] = "src/Acme.Plugins",
            ["assemblyName"] = "Acme.Plugins",
            ["namespace"] = "Acme.Plugins",
            ["table"] = "account",
            ["message"] = "Update",
            ["objectiveName"] = "DefaultAccountName",
        }));

        surUpdate.GetProperty("stepClassName").GetString().Should().Be("PostUpdate");
        surUpdate.GetProperty("objectiveReused").GetBoolean().Should().BeTrue(
            "la réutilisation doit se voir en revue, pas se deviner");
        surUpdate.GetProperty("filesWritten").EnumerateArray().Select(f => f.GetString())
            .Should().NotContain(f => f!.Contains("Services/account/DefaultAccountName.cs"),
                "le scaffold ne réécrit jamais un objectif existant");

        var etapeUpdate = await File.ReadAllTextAsync(Path.Combine(_repo, "src", "Acme.Plugins", "account", "PostUpdate.cs"));
        etapeUpdate.Should().Contain("new DefaultAccountName(context).Execute();");
        (await File.ReadAllTextAsync(objectif)).Should().Be(objectifAvant, "le code métier existant est intact");

        // 3. Business logic authored by the agent, committed in one batch.
        var service = (await File.ReadAllTextAsync(objectif))
            // Le marqueur suit le gabarit, passé en anglais par #130.
            .Replace("// TODO: the ticket's business rule.",
                "var target = _context.Target; if (target != null && !target.Contains(\"name\")) { target[\"name\"] = \"Sans nom\"; }");
        var commit = Json(await CallOkAsync(client, "commit_files", new()
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["files"] = new object[]
            {
                new { path = "src/Acme.Plugins/Services/account/DefaultAccountName.cs", content = service },
            },
            ["message"] = "règle de nommage par défaut",
        }));
        commit.GetProperty("changed").GetBoolean().Should().BeTrue();

        // Paths escaping the repository are refused.
        var escape = await client.CallToolAsync("commit_files", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["files"] = new object[] { new { path = "../../evil.cs", content = "x" } },
            ["message"] = "tentative",
        });
        escape.IsError.Should().BeTrue();
        Text(escape).Should().Contain("escapes the plugins repository");

        // 4. Real compilation: the generated project must build (net462 targeting pack may be
        // missing on the agent — then the failure names it, which is still a real signal).
        var build = Json(await CallOkAsync(client, "build_plugin", new()
        {
            ["runId"] = runId, ["planHash"] = planHash, ["projectPath"] = projectPath,
        }));
        build.GetProperty("artifactRef").GetString().Should().NotBeNullOrEmpty("the output is archived either way");
        if (!build.GetProperty("succeeded").GetBoolean())
        {
            build.GetProperty("output").GetString().Should()
                .Contain("net462", "the only tolerated failure is a missing .NET Framework targeting pack");
        }

        // 5. Registration: the coded rule refuses an Update step without filtering attributes.
        var noFilter = await client.CallToolAsync("register_step", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["pluginTypeName"] = "Acme.Plugins.AccountPreUpdatePlugin",
            ["message"] = "Update", ["table"] = "account",
        });
        noFilter.IsError.Should().BeTrue();
        Text(noFilter).Should().Contain("filtering attributes");

        var registered = Json(await CallOkAsync(client, "register_step", new()
        {
            ["runId"] = runId, ["planHash"] = planHash,
            ["pluginTypeName"] = "Acme.Plugins.AccountPreUpdatePlugin",
            ["message"] = "Update", ["table"] = "account",
            ["filteringAttributes"] = new[] { "telephone1" },
            ["stage"] = "PreOperation",
        }));
        registered.GetProperty("stage").GetString().Should().Be("PreOperation");
        _gateway.Registered!.FilteringAttributes.Should().ContainSingle().Which.Should().Be("telephone1");

        // Journal (I5): every pipeline step is traced.
        await using var db = CreateDb();
        var journal = await new ActionLogStore(db).GetByRunAsync(Guid.Parse(runId));
        journal.Select(e => e.ToolName).Should().Contain(
            ["create_plugin_branch", "scaffold_plugin", "commit_files", "build_plugin", "register_step"]);
    }

    [Fact]
    public async Task Existing_registrations_can_be_read_before_changing_a_plugin()
    {
        // Plugins were the only area of D365ConsultantAgent with no read tool: an agent could register and
        // disable steps but never see what was already in place. Modifying an Update step is the
        // case that made it blocking — registering one without its filtering attributes is refused
        // by a coded rule, so they have to be readable.
        _gateway.Registrations.Add(new DataversePluginRegistration(
            Guid.NewGuid(), "Contoso.Plugins", "1.0.0.0", IsManaged: false,
            [new DataversePluginTypeInfo(Guid.NewGuid(), "Contoso.Plugins.AccountPreUpdate",
                [new DataversePluginStepInfo(
                    Guid.NewGuid(), "Contoso.AccountPreUpdate: Update of account", "Update", "account",
                    Stage: 20, Mode: 0, Disabled: false, FilteringAttributes: "telephone1,name")])]));

        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{_baseUrl}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { [TenantResolutionMiddleware.TenantHeaderName] = Tenant },
        });
        await using var client = await McpClient.CreateAsync(transport);

        var listed = Json(await CallOkAsync(client, "list_plugin_registrations", new Dictionary<string, object?>
        {
            ["tableLogicalName"] = "account",
        }));

        var assembly = listed[0];
        assembly.GetProperty("assemblyName").GetString().Should().Be("Contoso.Plugins");
        var step = assembly.GetProperty("types")[0].GetProperty("steps")[0];
        step.GetProperty("message").GetString().Should().Be("Update");
        step.GetProperty("tableLogicalName").GetString().Should().Be("account");
        step.GetProperty("disabled").GetBoolean().Should().BeFalse();
        step.GetProperty("filteringAttributes").GetString().Should().Be("telephone1,name",
            "an Update step cannot be safely modified without them");

        // Read-only tool: no runId, no planHash, and the write gate must not demand them.
        var call = _gateway.LastListCall!.Value;
        call.Assembly.Should().BeNull();
        call.Table.Should().Be("account");
        call.IncludeManaged.Should().BeFalse(
            "managed assemblies stay out by default — an environment carries hundreds of them");
    }

    [Fact]
    public async Task A_plugin_failure_is_readable_and_an_empty_log_never_passes_for_a_clean_run()
    {
        // F-708. Le trou que ce tool comble : l'agent lisait l'enregistrement et le code, jamais
        // l'exécution. Le critère qui compte n'est pas « la trace remonte » — c'est qu'une réponse
        // vide reste interprétable, sans quoi un diagnostic se conclut sur du silence.
        _gateway.TraceReport = new DataversePluginTraceReport(
            PluginTraceSetting.All,
            [new DataversePluginTrace(
                Guid.NewGuid(), DateTime.UtcNow, "Contoso.Plugins.ExpenseLinePostUpdate", "Update",
                "contoso_expense", Depth: 1, Mode: "Synchronous", DurationMs: 412, HasException: true,
                ExceptionDetails: "System.NullReferenceException: Object reference not set...",
                MessageBlock: "Entering RecalculateReportTotal", Truncated: false,
                CorrelationId: Guid.NewGuid())]);

        var transport = new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri($"{_baseUrl}/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { [TenantResolutionMiddleware.TenantHeaderName] = Tenant },
        });
        await using var client = await McpClient.CreateAsync(transport);

        // Lecture seule : ni runId ni planHash, et la garde d'écriture ne doit pas les réclamer.
        var read = Json(await CallOkAsync(client, "read_plugin_traces", new Dictionary<string, object?>
        {
            ["typeName"] = "ExpenseLine",
            ["tableLogicalName"] = "contoso_expense",
            ["sinceMinutes"] = 120,
        }));

        var trace = read.GetProperty("traces")[0];
        trace.GetProperty("hasException").GetBoolean().Should().BeTrue();
        trace.GetProperty("exceptionDetails").GetString().Should().Contain("NullReferenceException");
        trace.GetProperty("typeName").GetString().Should().Be("Contoso.Plugins.ExpenseLinePostUpdate");
        trace.GetProperty("durationMs").GetInt32().Should().Be(412);

        var asked = _gateway.LastTraceQuery!;
        asked.TypeName.Should().Be("ExpenseLine");
        asked.TableLogicalName.Should().Be("contoso_expense");
        asked.SinceMinutes.Should().Be(120);
        asked.OnlyErrors.Should().BeTrue("la question posée est presque toujours « qu'est-ce qui a échoué »");

        // Trace éteinte : le réglage et le diagnostic voyagent, la liste vide ne se suffit pas.
        _gateway.TraceReport = new DataversePluginTraceReport(
            PluginTraceSetting.Off, [], PluginTraceDiagnostics.TracingOffDiagnostic);

        var off = Json(await CallOkAsync(client, "read_plugin_traces", []));
        off.GetProperty("traces").GetArrayLength().Should().Be(0);
        off.GetProperty("setting").GetString().Should().Be("Off");
        off.GetProperty("diagnostic").GetString().Should().Contain("not evidence that the plugin did not fail");

        // Un identifiant de corrélation illisible est refusé, jamais ignoré : filtrer sur autre
        // chose que ce qui a été demandé rendrait des traces étrangères à l'opération étudiée.
        var bad = await client.CallToolAsync("read_plugin_traces", new Dictionary<string, object?>
        {
            ["correlationId"] = "pas-un-guid",
        });
        bad.IsError.Should().BeTrue();
        Text(bad).Should().Contain("not a GUID");
    }

    private async Task<CallToolResult> CallOkAsync(McpClient client, string tool, Dictionary<string, object?> args)
    {
        var result = await client.CallToolAsync(tool, args);
        result.IsError.Should().NotBe(true, because: $"{tool} failed: {Text(result)}");
        return result;
    }
}
