using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Mcp.Tools;
using FluentAssertions;
using ModelContextProtocol;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// L8/#105 — flux, etape (a) d'ADR-020 : lecture et patch cible. Les tools doivent dire ce qu'ils ne
/// font pas (creer un flux, ajouter une etape) au lieu de le laisser decouvrir par un echec.
/// </summary>
public class FlowToolsTests
{
    private const string ClientData = """
    {"properties":{"connectionReferences":{"shared_office365":{"api":{"name":"shared_office365"}}},
    "definition":{"triggers":{"manual":{"type":"Request","kind":"Button"}},
    "actions":{"Envoyer_un_email":{"runAfter":{},"type":"OpenApiConnection",
    "inputs":{"host":{"apiId":"/providers/Microsoft.PowerApps/apis/shared_office365","operationId":"SendEmailV2"},
    "parameters":{"emailMessage/To":"equipe@contoso.example"}}}}}}}
    """;

    private sealed class Gateway : DataverseGatewayStubBase
    {
        public List<DataverseFlow> Flux { get; } = [];

        public string? Ecrit { get; private set; }

        public override Task<IReadOnlyList<DataverseFlow>> ListFlowsAsync(
            bool includeManaged = false, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DataverseFlow>>([.. Flux.Where(f => includeManaged || !f.IsManaged)]);

        public override Task<DataverseFlow?> GetFlowAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(Flux.FirstOrDefault(f => f.FlowId == id));

        public override Task UpdateFlowClientDataAsync(Guid id, string clientData, CancellationToken ct = default)
        {
            Ecrit = clientData;
            return Task.CompletedTask;
        }
    }

    private sealed class Runs(Run run) : IRunLifecycleService
    {
        public Task<Run?> GetAsync(Guid runId, CancellationToken ct = default) => Task.FromResult<Run?>(run);

        public Task<Run> StartRunAsync(string w, RunType t = RunType.Bug, string? s = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Run> TransitionAsync(Guid r, RunState t, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class Journal : IActionLogStore
    {
        public List<ActionLogEntry> Entries { get; } = [];

        public Task<ActionLogEntry> AppendAsync(ActionLogEntry e, CancellationToken ct = default)
        {
            Entries.Add(e);
            return Task.FromResult(e);
        }

        public Task<IReadOnlyList<ActionLogEntry>> GetByRunAsync(Guid r, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ActionLogEntry>>(Entries);

        public Task<string?> LastWriteToolSinceAsync(DateTime d, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);
    }

    private static readonly Guid FlowId = Guid.Parse("bbbbbbbb-1111-2222-3333-444444444444");

    private readonly Gateway _gateway = new();
    private readonly Journal _journal = new();
    private readonly Run _run = new() { WorkItemId = "WI-700" };

    private FlowTools Tools() => new(_gateway, new Runs(_run), _journal);

    private static DataverseFlow Flux(bool managed = false, string state = "Activated") =>
        new(FlowId, "Rapport quotidien", "Envoie le rapport", "flux-cloud", state, managed,
            "Camille Roux", null, null, ClientData);

    [Fact]
    public async Task La_lecture_rend_les_etapes_et_leurs_connecteurs()
    {
        _gateway.Flux.Add(Flux());

        var vue = await Tools().ReadAsync(_run.Id.ToString(), FlowId.ToString());

        vue.Actions.Should().ContainSingle().Which.Connector.Should().Be("shared_office365");
        vue.Triggers.Should().ContainSingle().Which.Kind.Should().Be("Button");
        vue.Connectors.Should().ContainSingle().Which.Should().Be("shared_office365");
        _journal.Entries.Should().Contain(e => e.ToolName == "read_flow");
    }

    [Fact]
    public async Task La_lecture_DIT_qu_on_ne_cree_ni_n_ajoute_d_etape()
    {
        // Etape (b) d'ADR-020, non livree. Le taire ferait conclure que D365ConsultantAgent est casse.
        _gateway.Flux.Add(Flux());

        var vue = await Tools().ReadAsync(_run.Id.ToString(), FlowId.ToString());

        vue.Editing.Should().Contain("TARGETED patch").And.Contain("I1").And.Contain("Power Automate");
    }

    [Fact]
    public async Task Le_patch_ecrit_le_JSON_CONSTRUIT_PAR_LE_SERVEUR_et_journalise_l_ancienne_valeur()
    {
        _gateway.Flux.Add(Flux());

        var resultat = await Tools().PatchParameterAsync(
            _run.Id.ToString(), "hash", FlowId.ToString(),
            "Envoyer_un_email", "emailMessage/To", "direction@contoso.example");

        resultat.PreviousValue.Should().Be("equipe@contoso.example");
        _gateway.Ecrit.Should().Contain("direction@contoso.example").And.Contain("SendEmailV2",
            "le reste de la definition est intact — le serveur a patche, pas reecrit");

        _journal.Entries.Should().Contain(e =>
            e.ToolName == "patch_flow_parameter" && e.Outcome == ActionOutcome.Success
            && e.PayloadJson!.Contains("equipe@contoso.example"));
    }

    [Fact]
    public async Task Le_patch_dit_si_le_flux_est_ACTIF_ou_eteint()
    {
        // « Draft » veut dire eteint. Patcher un flux eteint en croyant corriger la production est
        // l'erreur qui coute une journee.
        _gateway.Flux.Add(Flux(state: "Draft"));

        var resultat = await Tools().PatchParameterAsync(
            _run.Id.ToString(), "hash", FlowId.ToString(), "Envoyer_un_email", "emailMessage/To", "x@y.fr");

        resultat.Message.Should().Contain("Draft").And.Contain("will not run");
    }

    [Fact]
    public async Task Un_flux_GERE_n_est_pas_modifie()
    {
        _gateway.Flux.Add(Flux(managed: true));

        var act = () => Tools().PatchParameterAsync(
            _run.Id.ToString(), "hash", FlowId.ToString(), "Envoyer_un_email", "emailMessage/To", "x@y.fr");

        (await act.Should().ThrowAsync<McpException>())
            .Which.Message.Should().Contain("MANAGED").And.Contain("forbidden");

        _gateway.Ecrit.Should().BeNull();
        _journal.Entries.Should().Contain(e => e.Outcome == ActionOutcome.Refused);
    }

    [Fact]
    public async Task Un_flux_ABSENT_est_refuse_en_nommant_le_piege_des_flux_hors_solution()
    {
        // Seuls les flux d'une SOLUTION sont accessibles par code : ceux de « Mes flux » ne le sont
        // pas. Sans cette phrase, l'absence passerait pour un defaut du serveur.
        var act = () => Tools().ReadAsync(_run.Id.ToString(), Guid.NewGuid().ToString());

        (await act.Should().ThrowAsync<McpException>())
            .Which.Message.Should().Contain("list_flows").And.Contain("My flows");
    }

    [Fact]
    public async Task Les_flux_GERES_sont_exclus_de_la_liste_par_defaut()
    {
        _gateway.Flux.Add(Flux(managed: true));

        (await Tools().ListAsync(_run.Id.ToString())).Should().BeEmpty();
        (await Tools().ListAsync(_run.Id.ToString(), includeManaged: true)).Should().ContainSingle();
    }
}
