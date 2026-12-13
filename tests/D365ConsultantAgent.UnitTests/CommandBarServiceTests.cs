using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// F-503: the coded rules of command bar customization — a half-configured JavaScript button
/// is refused, a command that is not MODERN is refused with the classic-migration reason,
/// managed commands are refused, and buttons join the run's FIX.
/// </summary>
public class CommandBarServiceTests
{
    private sealed class FakeRuns : IRunLifecycleService
    {
        public Run? Run { get; set; }

        public Task<Run?> GetAsync(Guid runId, CancellationToken ct = default) =>
            Task.FromResult(Run?.Id == runId ? Run : null);

        public Task<Run> StartRunAsync(string w, RunType t = RunType.Bug, string? s = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Run> TransitionAsync(Guid r, RunState t, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeGateway : DataverseGatewayStubBase
    {
        public List<DataverseCommandInfo> Commands { get; } = [];

        public DataverseCommandSpec? Created { get; private set; }

        public (Guid Id, DataverseCommandUpdate Update)? Updated { get; private set; }

        public List<(int Type, Guid Id)> Adds { get; } = [];

        public Guid NewId { get; } = Guid.NewGuid();

        public override Task<DataversePublisher> GetSolutionPublisherAsync(string solution, CancellationToken ct = default) =>
            Task.FromResult(new DataversePublisher(Guid.NewGuid(), "ctspub", "CTS", "cts", false));

        // #158 — le nom d'une commande porte l'application dont il occupe la barre, donc le service
        // doit pouvoir la trouver. Ces applications sont le decor de tous les tests d'ajout.
        public static readonly Guid AppId = Guid.Parse("234939f1-a254-4075-aec9-0e0a53184a7d");

        public List<DataverseAppSummary> Apps { get; } =
            [new(AppId, "CTS Invoicing", "cts_Invoicing", false)];

        /// <summary>Table logique -> applications qui l'exposent.</summary>
        public Dictionary<Guid, List<string>> AppTables { get; } = new()
        {
            [AppId] = ["cts_invoice"],
        };

        public override Task<IReadOnlyList<DataverseAppSummary>> ListAppsAsync(
            bool includeManaged = false, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DataverseAppSummary>>(Apps);

        public override Task<IReadOnlyList<DataverseAppComponent>> ListAppComponentsAsync(
            Guid appId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DataverseAppComponent>>(
                (AppTables.TryGetValue(appId, out var tables) ? tables : [])
                    .Select(t => new DataverseAppComponent("entity", Guid.NewGuid(), t))
                    .ToList());

        public override Task<IReadOnlyList<DataverseCommandInfo>> ListCommandsAsync(
            string table, int? location = null, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DataverseCommandInfo>>(
                Commands.Where(c => location is null || c.Location == location).ToList());

        public string? CreatedInSolution { get; private set; }

        public string? UpdatedInSolution { get; private set; }

        public static readonly Guid TableId = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");

        public override Task<Guid> GetTableMetadataIdAsync(string tableLogicalName, CancellationToken ct = default) =>
            Task.FromResult(TableId);

        public override Task<Guid> CreateCommandAsync(
            DataverseCommandSpec spec, string solutionUniqueName, CancellationToken ct = default)
        {
            Created = spec;
            CreatedInSolution = solutionUniqueName;
            return Task.FromResult(NewId);
        }

        public override Task UpdateCommandAsync(
            Guid id, DataverseCommandUpdate update, string solutionUniqueName, CancellationToken ct = default)
        {
            Updated = (id, update);
            UpdatedInSolution = solutionUniqueName;
            return Task.CompletedTask;
        }

        public override Task AddSolutionComponentAsync(string s, int type, Guid id, bool a, bool d, CancellationToken ct = default)
        {
            Adds.Add((type, id));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeJournal : IActionLogStore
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

    private sealed class FakeUsage : IUsageRecorder
    {
        public List<string?> Metadata { get; } = [];

        public Task RecordAsync(UsageKind k, decimal q, string u, Guid? r = null, string? w = null, string? m = null, CancellationToken ct = default)
        {
            Metadata.Add(m);
            return Task.CompletedTask;
        }
    }

    private readonly FakeRuns _runs = new();
    private readonly FakeGateway _gateway = new();
    private readonly FakeJournal _journal = new();
    private readonly FakeUsage _usage = new();

    private CommandBarService CreateService() => new(_runs, _gateway, _journal, _usage);

    private Run ArrangeRun()
    {
        var run = new Run { WorkItemId = "WI-503", FixSolutionUniqueName = "FIX_CTS_WI503_commands" };
        _runs.Run = run;
        return run;
    }

    [Fact]
    public async Task Nothing_can_exist_outside_the_fix_because_the_write_names_it()
    {
        // Proposition #49. Avant : le bouton etait cree, PUIS rattache par un second appel. En
        // jouant T4 le 29/07/2026 sur l'environnement reel, ce second appel a echoue — le bouton
        // existait, hors de toute solution. Une personnalisation qu'aucune solution ne possede
        // n'est ni exportee, ni tracee, ni promue : exactement ce que l'invariant I4 interdit.
        //
        // Desormais la FIX voyage DANS l'ecriture : il n'existe plus d'instant ou le composant
        // existe sans appartenir a la solution.
        var run = ArrangeRun();

        await CreateService().AddButtonAsync(run.Id, new AddCommandButtonInput("cts_invoice", "Soumettre", "Form"));

        _gateway.CreatedInSolution.Should().Be(run.FixSolutionUniqueName,
            "la solution est nommee dans la requete d'ecriture, pas dans un geste separe");
        _gateway.Adds.Should().NotContain(a => a.Id == _gateway.NewId,
            "la COMMANDE n'est plus rattachee apres coup : c'etait l'etape qui pouvait echouer "
            + "APRES l'ecriture et laisser un composant orphelin (#49). La table, elle, est bien "
            + "ajoutee separement — c'est un autre composant, et c'est voulu (#51).");
    }

    [Fact]
    public async Task The_javascript_parameters_can_be_repaired_without_touching_the_function()
    {
        // Trouve le 29/07/2026 : le bouton Soumettre livre par T4 ne repondait pas. La fonction
        // etait bonne ; c'est `PrimaryControl` qui manquait, donc la commande appelait la fonction
        // SANS argument. Or les parametres n'etaient modifiables qu'a la CREATION — reparer un
        // bouton deja livre etait impossible avec les tools, et aucun tool ne permettait meme de
        // constater le manque (proposition #50).
        //
        // C'est souvent le seul correctif necessaire : on doit pouvoir le poser seul, sans
        // rejouer la fonction ni la web resource.
        var run = ArrangeRun();
        _gateway.Commands.Add(new DataverseCommandInfo(
            Guid.NewGuid(), "cts_Soumettre!cts_invoice!0", "Soumettre", 0, false, false));

        await CreateService().UpdateButtonAsync(run.Id, new UpdateCommandButtonInput(
            "cts_Soumettre!cts_invoice!0", JavaScriptParameters: "PrimaryControl"));

        _gateway.Updated!.Value.Update.JavaScriptParameters.Should().Be("PrimaryControl");
        _gateway.Updated.Value.Update.JavaScriptFunction.Should().BeNull(
            "reparer l'argument ne doit pas obliger a redeclarer la fonction");
        _gateway.UpdatedInSolution.Should().Be(run.FixSolutionUniqueName);
    }

    [Fact]
    public async Task Listing_commands_shows_what_each_one_actually_runs()
    {
        // Proposition #50. Le 29/07/2026, le bouton Soumettre livre par T4 ne faisait rien. Pour
        // instruire, il fallait comparer la configuration reelle a celle voulue — or la liste ne
        // rendait que le libelle et l'emplacement. Le manque a ete trouve par un humain qui a
        // clique, pas par l'outil : c'est le contraire de ce qu'on construit.
        //
        // Le champ decisif est `JavaScriptParameters` : vide, la fonction est appelee SANS aucun
        // argument, et le bouton parait inerte alors que tout le reste semble correct.
        var run = ArrangeRun();
        _gateway.Commands.Add(new DataverseCommandInfo(
            Guid.NewGuid(), "cts_Soumettre!cts_invoice!0", "Soumettre", 0, false, false,
            JavaScriptWebResource: "cts_/js/invoice_form.js",
            JavaScriptFunction: "Invoice.onSubmit",
            JavaScriptParameters: null));

        var listed = await CreateService().ListButtonsAsync("cts_invoice");

        var bouton = listed.Should().ContainSingle().Subject;
        bouton.JavaScriptFunction.Should().Be("Invoice.onSubmit");
        bouton.JavaScriptWebResource.Should().Be("cts_/js/invoice_form.js");
        bouton.JavaScriptParameters.Should().BeNull(
            "c'est CE vide qui explique un bouton inerte — il doit etre visible, pas devine");
    }

    [Fact]
    public async Task Un_bouton_sans_icone_se_voit_dans_la_liste()
    {
        // #157 — constate le 25/08/2026 sur le bouton Submit du ticket 205 : il est sorti avec la
        // piece de puzzle generique de la plateforme. Le parametre `fontIcon` existait, personne ne
        // l'avait rempli, et RIEN ne permettait de s'en apercevoir sans ouvrir l'application.
        //
        // Meme famille que le vide de `JavaScriptParameters` juste au-dessus : ce qui manque doit se
        // lire dans la liste, sinon un audit de l'existant ne peut pas le trouver.
        var run = ArrangeRun();
        _gateway.Commands.Add(new DataverseCommandInfo(
            Guid.NewGuid(), "ffm_Submit!contoso_expensereport!0", "Submit", 0, false, false,
            JavaScriptWebResource: "ffm_/contoso_expensereport/ffm_ribbon.js",
            JavaScriptFunction: "CONTOSO.Ribbon.onClick",
            JavaScriptParameters: "[{\"type\":5}]",
            FontIcon: null));

        var listed = await CreateService().ListButtonsAsync("contoso_expensereport");

        listed.Should().ContainSingle().Which.FontIcon.Should().BeNull(
            "null = aucune icone posee, donc la piece de puzzle — et il faut pouvoir le constater");
    }

    [Fact]
    public async Task L_icone_posee_est_rendue_telle_quelle()
    {
        var run = ArrangeRun();
        _gateway.Commands.Add(new DataverseCommandInfo(
            Guid.NewGuid(), "ffm_Submit!contoso_expensereport!0", "Submit", 0, false, false,
            FontIcon: "Send"));

        var listed = await CreateService().ListButtonsAsync("contoso_expensereport");

        listed.Should().ContainSingle().Which.FontIcon.Should().Be("Send");
    }

    [Fact]
    public async Task Adding_a_button_puts_the_target_table_in_the_fix_so_the_change_is_published()
    {
        // Proposition #51, le defaut le plus grave de la campagne. En jouant T4 le 29/07/2026 : le
        // bouton etait cree, correctement configure, `check_missing_dependencies` repondait
        // `exportReady: true` sans rien reclamer, le Solution Checker rendait `pass` — et le bouton
        // restait INERTE. La FIX ne contenait aucune table, donc `publish_customizations` ne
        // publiait rien de `contoso_expensereport`, donc la barre de commandes n'etait jamais
        // rafraichie cote client.
        //
        // Ce qui rendait ce defaut grave n'est pas la panne : c'est que TOUS les controles etaient
        // au vert. Un consultant aurait livre, la PR aurait ete fusionnee, et l'utilisateur final
        // aurait clique dans le vide.
        //
        // Le composant qu'on modifie n'est pas seulement la commande : c'est la barre de commandes
        // D'UNE TABLE. La table doit donc rejoindre la FIX, comme sa colonne le fait deja.
        var run = ArrangeRun();

        await CreateService().AddButtonAsync(run.Id, new AddCommandButtonInput("cts_invoice", "Soumettre", "Form"));

        _gateway.Adds.Should().ContainSingle(a => a.Id == FakeGateway.TableId,
            "sans la table dans la FIX, la publication n'atteint jamais le client");
    }

    [Fact]
    public async Task Hiding_a_button_also_puts_its_table_in_the_fix()
    {
        // Masquer un bouton est une modification de la meme barre de commandes : elle a besoin de
        // la meme publication pour produire un effet.
        var run = ArrangeRun();
        _gateway.Commands.Add(new DataverseCommandInfo(
            Guid.NewGuid(), "cts_Supprimer!cts_invoice!0", "Supprimer", 0, false, false));

        await CreateService().HideButtonAsync(run.Id, "cts_Supprimer!cts_invoice!0");

        _gateway.Adds.Should().ContainSingle(a => a.Id == FakeGateway.TableId);
    }

    [Fact]
    public async Task Configuration_only_button_needs_no_javascript()
    {
        var run = ArrangeRun();

        var result = await CreateService().AddButtonAsync(run.Id,
            new AddCommandButtonInput("cts_invoice", "Recalculer", "Form", Tooltip: "Relance le calcul"));

        result.ActionType.Should().Be("None", "a button can exist without any code");
        _gateway.Created!.OnClickEventType.Should().Be(0);
        _gateway.Created.Location.Should().Be(0, "Form");
        // #158 — le nom porte l'application dont il occupe la barre. Sans ce segment le bouton
        // fonctionne, mais le concepteur de commandes ne le liste pas et le client ne peut plus le
        // reprendre a la main.
        _gateway.Created.UniqueName.Should().Be(
            "cts_Recalculer!234939f1a2544075aec90e0a53184a7d!cts_Invoicing!cts_invoice!0");
        _gateway.CreatedInSolution.Should().Be(run.FixSolutionUniqueName,
            "the command joins the run's FIX through the write itself, never through a second call");
    }

    [Fact]
    public async Task Javascript_button_carries_its_web_resource_and_function()
    {
        var run = ArrangeRun();

        var result = await CreateService().AddButtonAsync(run.Id, new AddCommandButtonInput(
            "cts_invoice", "Valider", "MainGrid",
            JavaScriptWebResource: "cts_/js/invoice_form.js",
            JavaScriptFunction: "Invoice.onValidate"));

        result.ActionType.Should().Be("JavaScript");
        _gateway.Created!.OnClickEventType.Should().Be(2);
        _gateway.Created.Location.Should().Be(1, "MainGrid");
        _gateway.Created.JavaScriptFunction.Should().Be("Invoice.onValidate");
    }

    [Theory]
    [InlineData("cts_/js/f.js", null)]
    [InlineData(null, "F.onClick")]
    public async Task A_half_configured_javascript_button_is_refused(string? webResource, string? function)
    {
        var run = ArrangeRun();

        var act = () => CreateService().AddButtonAsync(run.Id, new AddCommandButtonInput(
            "cts_invoice", "Valider", JavaScriptWebResource: webResource, JavaScriptFunction: function));

        (await act.Should().ThrowAsync<CommandBarException>())
            .Which.Message.Should().Contain("BOTH");
        _gateway.Created.Should().BeNull("nothing must be created on refusal");
        _journal.Entries.Should().ContainSingle(e => e.Outcome == ActionOutcome.Refused);
        _usage.Metadata.Should().ContainSingle().Which.Should().Contain("refused");
    }

    [Fact]
    public async Task Hiding_a_command_that_is_not_modern_explains_the_migration_limitation()
    {
        var run = ArrangeRun();

        var act = () => CreateService().HideButtonAsync(run.Id, "Mscrm.Form.account.Delete!account!0");

        (await act.Should().ThrowAsync<CommandBarException>())
            .Which.Message.Should().Contain("classic command").And.Contain("migrates");
        _gateway.Updated.Should().BeNull();
    }

    [Fact]
    public async Task Hiding_a_modern_command_flips_the_flag_and_joins_the_fix()
    {
        var run = ArrangeRun();
        var id = Guid.NewGuid();
        _gateway.Commands.Add(new DataverseCommandInfo(id, "cts_Valider!cts_invoice!0", "Valider", 0, false, false));

        var result = await CreateService().HideButtonAsync(run.Id, "cts_Valider!cts_invoice!0");

        result.Hidden.Should().BeTrue();
        _gateway.Updated!.Value.Update.Hidden.Should().BeTrue();
        _gateway.UpdatedInSolution.Should().Be(run.FixSolutionUniqueName,
            "hiding joins the FIX through the write itself — a separate add could fail after the flag flipped");
    }

    [Fact]
    public async Task A_managed_command_is_refused()
    {
        var run = ArrangeRun();
        _gateway.Commands.Add(new DataverseCommandInfo(
            Guid.NewGuid(), "msdyn.Something!cts_invoice!0", "Something", 0, false, IsManaged: true));

        var act = () => CreateService().HideButtonAsync(run.Id, "msdyn.Something!cts_invoice!0");

        (await act.Should().ThrowAsync<CommandBarException>())
            .Which.Message.Should().Contain("managed");
    }

    [Fact]
    public async Task A_duplicate_button_points_to_the_update_tool()
    {
        var run = ArrangeRun();
        _gateway.Commands.Add(new DataverseCommandInfo(
            Guid.NewGuid(), "cts_Valider!cts_invoice!0", "Valider", 0, false, false));

        var act = () => CreateService().AddButtonAsync(run.Id,
            new AddCommandButtonInput("cts_invoice", "Valider"));

        // Le bouton en place porte l'ANCIEN nom a trois segments. Le doublon doit quand meme etre
        // vu : sinon #158 aurait pose un second bouton portant le meme libelle sur la meme barre.
        (await act.Should().ThrowAsync<CommandBarException>())
            .Which.Message.Should().Contain("update_command_button");
    }

    [Fact]
    public async Task Un_doublon_sous_l_ancien_nom_explique_pourquoi_il_n_est_pas_editable()
    {
        // #158 — quand le doublon trouve est un nom court, le refus dit ce qu'il implique : le
        // concepteur ne le listera jamais, et un nom unique ne se renomme pas.
        var run = ArrangeRun();
        _gateway.Commands.Add(new DataverseCommandInfo(
            Guid.NewGuid(), "cts_Valider!cts_invoice!0", "Valider", 0, false, false));

        var act = () => CreateService().AddButtonAsync(run.Id,
            new AddCommandButtonInput("cts_invoice", "Valider"));

        var message = (await act.Should().ThrowAsync<CommandBarException>()).Which.Message;
        message.Should().Contain("command designer cannot list it");
        message.Should().Contain("immutable");
    }

    // ---------------------------------------------------------------------------------------
    // #176 — migrer un bouton ecrit avant #158 sans quitter le produit.
    //
    // Le test de collision portait sur l'EXISTENCE : masquer l'ancien ne debloquait rien, alors
    // que le refus disait « hidden or deleted ». Mesure le 27/08 par une session pair, qui a
    // masque, reessaye, obtenu le meme refus, puis remis en etat. Sans tool de suppression, la
    // seule issue etait le portail — ou renommer un bouton que les utilisateurs voient.
    // ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Un_ancien_bouton_masque_ne_bloque_plus_son_remplacant()
    {
        var run = ArrangeRun();
        _gateway.Commands.Add(new DataverseCommandInfo(
            Guid.NewGuid(), "cts_Valider!cts_invoice!0", "Valider", 0, Hidden: true, IsManaged: false));

        var result = await CreateService().AddButtonAsync(run.Id,
            new AddCommandButtonInput("cts_invoice", "Valider"));

        result.UniqueName.Should().Contain("!cts_Invoicing!", "le remplacant porte l'application");
        result.Replaces.Should().Be("cts_Valider!cts_invoice!0",
            "la migration doit se lire dans le resultat, pas passer pour une creation ordinaire");
    }

    [Fact]
    public async Task Un_ancien_bouton_VISIBLE_bloque_toujours()
    {
        // Deux boutons visibles au meme libelle sur la meme barre : c'est la confusion que cette
        // verification existe pour empecher. Masquer est un geste delibere, pas un effet de bord.
        var run = ArrangeRun();
        _gateway.Commands.Add(new DataverseCommandInfo(
            Guid.NewGuid(), "cts_Valider!cts_invoice!0", "Valider", 0, Hidden: false, IsManaged: false));

        var act = () => CreateService().AddButtonAsync(run.Id,
            new AddCommandButtonInput("cts_invoice", "Valider"));

        await act.Should().ThrowAsync<CommandBarException>();
    }

    [Fact]
    public async Task Le_refus_dit_de_masquer_d_abord_et_ne_promet_aucune_suppression()
    {
        var run = ArrangeRun();
        _gateway.Commands.Add(new DataverseCommandInfo(
            Guid.NewGuid(), "cts_Valider!cts_invoice!0", "Valider", 0, false, false));

        var act = () => CreateService().AddButtonAsync(run.Id,
            new AddCommandButtonInput("cts_invoice", "Valider"));

        var message = (await act.Should().ThrowAsync<CommandBarException>()).Which.Message;
        message.Should().Contain("HIDE IT FIRST");
        message.Should().Contain("Nothing deletes it",
            "l'ancien texte disait « hidden or deleted » et laissait croire a une suppression");
    }

    [Fact]
    public async Task Un_bouton_au_nouveau_nom_deja_masque_bloque_toujours()
    {
        // La derogation ne vaut QUE pour migrer un nom court. Un bouton deja migre, masque par
        // choix, ne doit pas se faire ecraser par une creation silencieuse.
        var run = ArrangeRun();
        var nouveau = ModernCommandName.For("cts", FakeGateway.AppId, "cts_Invoicing", "cts_invoice", "Valider", 0);
        _gateway.Commands.Add(new DataverseCommandInfo(
            Guid.NewGuid(), nouveau, "Valider", 0, Hidden: true, IsManaged: false));

        var act = () => CreateService().AddButtonAsync(run.Id,
            new AddCommandButtonInput("cts_invoice", "Valider"));

        await act.Should().ThrowAsync<CommandBarException>();
    }

    [Fact]
    public async Task Une_creation_ordinaire_ne_pretend_rien_remplacer()
    {
        var run = ArrangeRun();

        var result = await CreateService().AddButtonAsync(run.Id,
            new AddCommandButtonInput("cts_invoice", "Valider"));

        result.Replaces.Should().BeNull();
    }

    [Fact]
    public async Task Sans_application_exposant_la_table_le_bouton_est_refuse()
    {
        // Deviner l'application reviendrait a poser un bouton dans une barre que personne n'a
        // choisie — et le nom est immuable une fois ecrit.
        var run = ArrangeRun();
        _gateway.AppTables[FakeGateway.AppId].Clear();

        var act = () => CreateService().AddButtonAsync(run.Id,
            new AddCommandButtonInput("cts_invoice", "Valider"));

        (await act.Should().ThrowAsync<CommandBarException>())
            .Which.Message.Should().Contain("No unmanaged app exposes");
    }

    [Fact]
    public async Task Plusieurs_applications_font_du_choix_une_decision_de_plan()
    {
        var run = ArrangeRun();
        var seconde = Guid.NewGuid();
        _gateway.Apps.Add(new DataverseAppSummary(seconde, "CTS Ventes", "cts_Ventes", false));
        _gateway.AppTables[seconde] = ["cts_invoice"];

        var act = () => CreateService().AddButtonAsync(run.Id,
            new AddCommandButtonInput("cts_invoice", "Valider"));

        var message = (await act.Should().ThrowAsync<CommandBarException>()).Which.Message;
        message.Should().Contain("cts_Invoicing").And.Contain("cts_Ventes");
        message.Should().Contain("appUniqueName", "le refus doit dire comment le lever");
    }

    [Fact]
    public async Task L_application_nommee_explicitement_est_retenue()
    {
        var run = ArrangeRun();
        var seconde = Guid.NewGuid();
        _gateway.Apps.Add(new DataverseAppSummary(seconde, "CTS Ventes", "cts_Ventes", false));
        _gateway.AppTables[seconde] = ["cts_invoice"];

        await CreateService().AddButtonAsync(run.Id,
            new AddCommandButtonInput("cts_invoice", "Valider", AppUniqueName: "cts_Ventes"));

        _gateway.Created!.UniqueName.Should().Contain("!cts_Ventes!");
    }

    [Fact]
    public async Task Une_application_inconnue_est_refusee_en_nommant_celles_qui_existent()
    {
        var run = ArrangeRun();

        var act = () => CreateService().AddButtonAsync(run.Id,
            new AddCommandButtonInput("cts_invoice", "Valider", AppUniqueName: "cts_Inexistante"));

        (await act.Should().ThrowAsync<CommandBarException>())
            .Which.Message.Should().Contain("cts_Invoicing");
    }

    [Fact]
    public async Task Unknown_location_is_refused()
    {
        var run = ArrangeRun();

        var act = () => CreateService().AddButtonAsync(run.Id,
            new AddCommandButtonInput("cts_invoice", "Valider", "Nowhere"));

        (await act.Should().ThrowAsync<CommandBarException>())
            .Which.Message.Should().Contain("Form, MainGrid, SubGrid");
    }
}
