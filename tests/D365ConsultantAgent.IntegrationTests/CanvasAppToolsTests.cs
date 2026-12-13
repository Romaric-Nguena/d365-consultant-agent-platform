using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Mcp.Tools;
using FluentAssertions;
using ModelContextProtocol;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// L10b — applications canvas, en LECTURE. L'ecriture n'est pas livree, et c'est un choix documente
/// par ADR-021 : `pac canvas pack`/`unpack` sont deprecies, et aucune commande `pac` ne deploie un
/// `.msapp`. Les tools doivent donc dire ce qu'ils ne font pas, au lieu de le laisser decouvrir.
/// </summary>
public class CanvasAppToolsTests
{
    private sealed class Gateway : DataverseGatewayStubBase
    {
        public List<DataverseCanvasApp> Apps { get; } = [];

        public bool? ManagedDemande { get; private set; }

        public override Task<IReadOnlyList<DataverseCanvasApp>> ListCanvasAppsAsync(
            bool includeManaged = false, CancellationToken ct = default)
        {
            ManagedDemande = includeManaged;
            return Task.FromResult<IReadOnlyList<DataverseCanvasApp>>(
                [.. Apps.Where(a => includeManaged || !a.IsManaged)]);
        }

        public override Task<DataverseCanvasApp?> GetCanvasAppAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(Apps.FirstOrDefault(a => a.CanvasAppId == id));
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

    private static readonly Guid AppId = Guid.Parse("aaaaaaaa-1111-2222-3333-444444444444");

    private readonly Gateway _gateway = new();
    private readonly Journal _journal = new();
    private readonly Run _run = new() { WorkItemId = "WI-600" };

    private CanvasAppTools Tools() => new(_gateway, new Runs(_run), _journal);

    private static DataverseCanvasApp App(
        Guid? id = null, bool managed = false, string? connexions = null, string? bases = null) =>
        new(id ?? AppId,
            Name: "3d5f0c7a-9b2e-4a1f-8c6d-2e0b7f4a1c93",
            DisplayName: "Note de frais mobile",
            Description: "Saisie des depenses en mobilite",
            IsManaged: managed,
            Type: "classic",
            Status: "Published",
            AppVersion: "2026-08-18T09:00:00Z",
            CreatedTime: new DateTime(2026, 3, 1, 9, 0, 0, DateTimeKind.Utc),
            LastModifiedTime: new DateTime(2026, 8, 1, 9, 0, 0, DateTimeKind.Utc),
            LastPublishTime: new DateTime(2026, 8, 2, 9, 0, 0, DateTimeKind.Utc),
            Owner: "Camille Roux",
            ConnectionReferencesJson: connexions,
            DatabaseReferencesJson: bases);

    [Fact]
    public async Task La_liste_rend_le_nom_D_AFFICHAGE_car_le_nom_unique_est_un_GUID()
    {
        // Specificite des apps canvas : leur nom unique est souvent un GUID. Ne rendre que lui
        // produirait un rapport ou aucun humain ne reconnait ses propres applications.
        _gateway.Apps.Add(App());

        var liste = await Tools().ListAsync(_run.Id.ToString());

        var vue = liste.Should().ContainSingle().Subject;
        vue.DisplayName.Should().Be("Note de frais mobile");
        vue.Name.Should().Be("3d5f0c7a-9b2e-4a1f-8c6d-2e0b7f4a1c93");
        vue.Type.Should().Be("classic");
        _journal.Entries.Should().Contain(e => e.ToolName == "list_canvas_apps");
    }

    [Fact]
    public async Task Les_applications_GEREES_sont_exclues_par_defaut()
    {
        _gateway.Apps.Add(App(managed: true));

        (await Tools().ListAsync(_run.Id.ToString())).Should().BeEmpty();
        _gateway.ManagedDemande.Should().BeFalse();

        (await Tools().ListAsync(_run.Id.ToString(), includeManaged: true)).Should().ContainSingle();
    }

    [Fact]
    public async Task La_description_rend_les_CONNECTEURS_et_les_TABLES()
    {
        // C'est la moitie des questions d'une TMA : de quoi cette app depend-elle ? Aujourd'hui
        // l'agent ne pouvait pas y repondre du tout, une app canvas lui etant invisible.
        _gateway.Apps.Add(App(
            connexions: """{ "c1": { "displayName": "Office 365 Outlook" } }""",
            bases: """{ "default.cds": { "dataSources": { "D": { "logicalName": "contoso_expense" } } } }"""));

        var vue = await Tools().DescribeAsync(_run.Id.ToString(), AppId.ToString());

        vue.Connectors.Should().ContainSingle().Which.Should().Be("Office 365 Outlook");
        vue.Tables.Should().ContainSingle().Which.Should().Be("contoso_expense");
        vue.DependenciesNotRecognised.Should().BeNull();
        vue.Owner.Should().Be("Camille Roux");
    }

    [Fact]
    public async Task La_description_DIT_qu_une_app_canvas_ne_se_modifie_pas_par_D365ConsultantAgent()
    {
        // ADR-021 : `pac canvas pack`/`unpack` sont deprecies et aucune commande pac ne deploie un
        // `.msapp`. Le taire laisserait l'agent tenter une ecriture qui n'existe pas, puis conclure
        // que D365ConsultantAgent est casse.
        _gateway.Apps.Add(App());

        var vue = await Tools().DescribeAsync(_run.Id.ToString(), AppId.ToString());

        vue.Editing.Should().Contain("NOT modified through D365ConsultantAgent")
            .And.Contain("deprecated")
            .And.Contain("Power Apps Studio");
    }

    [Fact]
    public async Task Une_forme_de_dependance_NON_RECONNUE_remonte_jusqu_au_tool()
    {
        _gateway.Apps.Add(App(connexions: """{ "c1": { "inconnu": 42 } }"""));

        var vue = await Tools().DescribeAsync(_run.Id.ToString(), AppId.ToString());

        vue.Connectors.Should().BeEmpty();
        vue.DependenciesNotRecognised.Should().Contain("Do not conclude");
    }

    [Fact]
    public async Task Une_application_ABSENTE_est_refusee_en_nommant_le_piege_du_nom_unique()
    {
        var act = () => Tools().DescribeAsync(_run.Id.ToString(), Guid.NewGuid().ToString());

        (await act.Should().ThrowAsync<McpException>())
            .Which.Message.Should().Contain("list_canvas_apps").And.Contain("often a GUID");
    }
}
