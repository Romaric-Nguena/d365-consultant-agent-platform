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
/// F-102 over MCP HTTP with a stubbed gateway: segmented add/remove behind the I2 gate,
/// missing-dependency report before export.
/// </summary>
[Collection("postgres")]
public class ComponentToolsMcpTests : IAsyncLifetime
{
    private sealed class StubGateway : DataverseGatewayStubBase
    {
        public record AddCall(string Solution, int Type, Guid Id, bool AddRequired, bool NoSubcomponents);

        public List<AddCall> Adds { get; } = [];

        public List<Guid> Removes { get; } = [];

        public List<DataverseDependency> Missing { get; } = [];

        /// <summary>Ce que l'environnement sait nommer, par « type:nom » (#117).</summary>
        public Dictionary<string, Guid> Connus { get; } = [];

        public override Task<Guid?> ResolveAppComponentIdAsync(
            string componentType, string name, string? table = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(Connus.TryGetValue($"{componentType}:{name}", out var id) ? id : (Guid?)null);

        public override Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DataversePublisher>>(
                [new DataversePublisher(Guid.NewGuid(), "acmepub", "Acme", "cts", false)]);

        public override Task<Guid> CreateSolutionAsync(DataverseSolutionSpec spec, CancellationToken cancellationToken = default) =>
            Task.FromResult(Guid.NewGuid());

        public override Task AddSolutionComponentAsync(string solutionUniqueName, int componentType, Guid componentId, bool addRequiredComponents, bool doNotIncludeSubcomponents, CancellationToken cancellationToken = default)
        {
            Adds.Add(new AddCall(solutionUniqueName, componentType, componentId, addRequiredComponents, doNotIncludeSubcomponents));
            return Task.CompletedTask;
        }

        public override Task RemoveSolutionComponentAsync(string solutionUniqueName, int componentType, Guid componentId, CancellationToken cancellationToken = default)
        {
            Removes.Add(componentId);
            return Task.CompletedTask;
        }

        public override Task<IReadOnlyList<DataverseDependency>> RetrieveMissingDependenciesAsync(string solutionUniqueName, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<DataverseDependency>>(Missing);

        /// <summary>#52 — la plateforme sait nommer ; le test verifie qu'on le remonte.</summary>
        public Dictionary<Guid, DataverseComponentName> Noms { get; } = [];

        public override Task<IReadOnlyDictionary<Guid, DataverseComponentName>> ResolveComponentNamesAsync(
            IReadOnlyList<DataverseComponentRef> components, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, DataverseComponentName>>(
                components.Where(c => Noms.ContainsKey(c.ComponentId))
                    .ToDictionary(c => c.ComponentId, c => Noms[c.ComponentId]));
    }

    private const string Tenant = "mcp_comp";
    private const string Plan = """{"workItem":"WI-9300","steps":[{"op":"add_component_segmented"}]}""";

    private readonly PostgresContainerFixture _fixture;
    private readonly StubGateway _gateway = new();
    private WebApplication? _app;
    private string _baseUrl = string.Empty;

    public ComponentToolsMcpTests(PostgresContainerFixture fixture)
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

    private static JsonElement Json(CallToolResult result)
    {
        result.IsError.Should().NotBe(true, because: result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text);
        return JsonDocument.Parse(result.Content.OfType<TextContentBlock>().First().Text).RootElement;
    }

    [Fact]
    public async Task Segmented_component_lifecycle_through_mcp()
    {
        await using var client = await CreateClientAsync();
        var planHash = PlanHash.Compute(Plan);
        var columnId = Guid.NewGuid();

        // Arrange: run + approval + FIX.
        var runId = Json(await client.CallToolAsync("start_run", new Dictionary<string, object?>
        {
            ["workItemId"] = "WI-9300",
        })).GetProperty("runId").GetString()!;
        await client.CallToolAsync("record_approval", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["gate"] = "g1", ["planJson"] = Plan, ["approvedBy"] = "consultant@consultancy.example",
        });
        await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "delai_relance",
        });

        // The write gate protects add_component_segmented too (tampered hash).
        var gated = await client.CallToolAsync("add_component_segmented", new Dictionary<string, object?>
        {
            ["runId"] = runId,
            ["planHash"] = PlanHash.Compute("tampered"),
            ["componentType"] = "column",
            ["componentId"] = columnId.ToString(),
        });
        gated.IsError.Should().BeTrue("add_component_segmented must be behind the I2 gate");
        _gateway.Adds.Should().BeEmpty();

        // Segmented add.
        var added = Json(await client.CallToolAsync("add_component_segmented", new Dictionary<string, object?>
        {
            ["runId"] = runId,
            ["planHash"] = planHash,
            ["componentType"] = "column",
            ["componentId"] = columnId.ToString(),
        }));
        added.GetProperty("operation").GetString().Should().Be("add");
        var call = _gateway.Adds.Should().ContainSingle().Subject;
        call.AddRequired.Should().BeFalse("dependencies are added explicitly, not in bulk (I4)");
        call.Solution.Should().Be("FIX_CTS_WI9300_delai_relance");

        // Missing dependencies are reported before export. Le composant requis est celui que ce
        // run vient d'ajouter : c'est ce qui en fait un defaut d'EMPAQUETAGE, seul cas bloquant
        // depuis ADR-017 (#53). Une dependance vers un composant jamais touche par le run est
        // preexistante chez le client, donc signalee sans bloquer.
        _gateway.Missing.Add(new DataverseDependency(1, columnId, 26, Guid.NewGuid()));
        _gateway.Noms[columnId] = new DataverseComponentName("demo_dossier", "Dossier");
        var report = Json(await client.CallToolAsync("check_missing_dependencies", new Dictionary<string, object?>
        {
            ["runId"] = runId,
        }));
        report.GetProperty("exportReady").GetBoolean().Should().BeFalse();
        report.GetProperty("missing")[0].GetProperty("requiredComponentType").GetString().Should().Be("table");
        report.GetProperty("preexisting").GetArrayLength().Should().Be(0);

        // #52 : le rapport porte des NOMS, pas seulement des identifiants. Sans eux, le consultant
        // recoit un refus et des GUID opaques — et l'agent, faute de nom, DEDUIT une identite et
        // l'annonce comme une lecture (mesure le 29/07/2026).
        report.GetProperty("missing")[0].GetProperty("requiredName").GetString().Should().Be("demo_dossier");
        report.GetProperty("missing")[0].GetProperty("requiredDisplayName").GetString().Should().Be("Dossier");

        // …but platform content the target already owns is reported apart, and does not block: the
        // agent must see over the wire that it has nothing to add to the client FIX.
        _gateway.Missing.Clear();
        _gateway.Missing.Add(new DataverseDependency(
            1, Guid.NewGuid(), 2, Guid.NewGuid(), "System", RequiredComponentIsManaged: true));
        report = Json(await client.CallToolAsync("check_missing_dependencies", new Dictionary<string, object?>
        {
            ["runId"] = runId,
        }));
        report.GetProperty("exportReady").GetBoolean().Should().BeTrue();
        report.GetProperty("missing").GetArrayLength().Should().Be(0);
        report.GetProperty("providedByTarget")[0].GetProperty("providedBySolution").GetString().Should().Be("System");

        // Remove.
        var removed = Json(await client.CallToolAsync("remove_component", new Dictionary<string, object?>
        {
            ["runId"] = runId,
            ["planHash"] = planHash,
            ["componentType"] = "column",
            ["componentId"] = columnId.ToString(),
        }));
        removed.GetProperty("operation").GetString().Should().Be("remove");
        _gateway.Removes.Should().ContainSingle().Which.Should().Be(columnId);

        // Adding to a run without FIX is refused with an actionable message.
        var otherRun = Json(await client.CallToolAsync("start_run", new Dictionary<string, object?>
        {
            ["workItemId"] = "WI-9301",
        })).GetProperty("runId").GetString()!;
        await client.CallToolAsync("record_approval", new Dictionary<string, object?>
        {
            ["runId"] = otherRun, ["gate"] = "g1", ["planJson"] = Plan, ["approvedBy"] = "consultant@consultancy.example",
        });
        var noFix = await client.CallToolAsync("add_component_segmented", new Dictionary<string, object?>
        {
            ["runId"] = otherRun,
            ["planHash"] = planHash,
            ["componentType"] = "column",
            ["componentId"] = columnId.ToString(),
        });
        noFix.IsError.Should().BeTrue();
        noFix.Content.OfType<TextContentBlock>().First().Text.Should().Contain("create_fix_solution first");
    }

    [Fact]
    public async Task Un_composant_se_designe_par_son_NOM_et_le_refus_est_PROPRE()
    {
        // #117 : ces deux tools exigeaient un GUID la ou tout le reste resout par nom depuis #52
        // puis #104 — et c'etaient les plus couteux a se tromper.
        // #115 : un refus de gouvernance revient desormais comme resultat d'erreur du TOOL, plus
        // comme exception relancee. La bibliotheque MCP ne le journalise donc plus au niveau Error
        // sous « threw an unhandled exception », et n'ajoute plus son prefixe au message.
        await using var client = await CreateClientAsync();

        var colonne = Guid.NewGuid();
        _gateway.Connus["column:cts_delai"] = colonne;

        var runId = Json(await client.CallToolAsync("start_run", new Dictionary<string, object?>
        {
            ["workItemId"] = "WI-9310",
        })).GetProperty("runId").GetString()!;

        var planHash = PlanHash.Compute(Plan);
        await client.CallToolAsync("record_approval", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["gate"] = "g1", ["planJson"] = Plan, ["approvedBy"] = "consultant@consultancy.example",
        });
        await client.CallToolAsync("create_fix_solution", new Dictionary<string, object?>
        {
            ["runId"] = runId, ["planHash"] = planHash, ["slug"] = "delai_relance",
        });

        // Le nom suffit : le serveur resout l'identifiant.
        var ajoute = Json(await client.CallToolAsync("add_component_segmented", new Dictionary<string, object?>
        {
            ["runId"] = runId,
            ["planHash"] = planHash,
            ["componentType"] = "column",
            ["name"] = "cts_delai",
            ["table"] = "cts_dossier",
        }));
        ajoute.GetProperty("operation").GetString().Should().Be("add");
        _gateway.Adds.Should().ContainSingle().Which.Id.Should().Be(colonne, "c'est l'identifiant resolu");

        // Un nom inconnu est refuse EN LE NOMMANT, pas par une erreur de plateforme.
        var inconnu = await client.CallToolAsync("add_component_segmented", new Dictionary<string, object?>
        {
            ["runId"] = runId,
            ["planHash"] = planHash,
            ["componentType"] = "column",
            ["name"] = "cts_absente",
            ["table"] = "cts_dossier",
        });

        inconnu.IsError.Should().BeTrue();
        var texte = inconnu.Content.OfType<TextContentBlock>().First().Text;
        texte.Should().Contain("cts_absente").And.Contain("cts_dossier");

        // #115 : le message est celui du refus, sans l'enveloppe que la bibliotheque ajoutait quand
        // l'exception lui remontait.
        texte.Should().NotContain("An error occurred invoking");
    }
}
