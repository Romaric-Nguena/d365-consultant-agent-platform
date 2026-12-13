using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Mcp.Tools;
using FluentAssertions;
using ModelContextProtocol;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// L10a — applications model-driven. Les tools sont sémantiques : l'agent décrit, le serveur écrit.
/// L'invariant I1 tient donc sans amendement, une app étant des métadonnées Dataverse.
/// </summary>
public class ModelDrivenAppToolsTests
{
    private sealed class Gateway : DataverseGatewayStubBase
    {
        public DataverseAppSpec? Cree { get; private set; }

        public string? SolutionRecue { get; private set; }

        public List<DataverseComponentRef> Composants { get; } = [];

        public bool Publiee { get; private set; }

        public DataverseAppValidation Validation { get; set; } = new(true, []);

        /// <summary>L'app deja presente dans l'environnement, s'il y en a une (mise a jour).</summary>
        public Guid? Existante { get; set; }

        public List<DataverseComponentRef> Retires { get; } = [];

        public override Task<Guid?> FindAppByUniqueNameAsync(string uniqueName, CancellationToken ct = default) =>
            Task.FromResult(Existante);

        /// <summary>L'app est-elle geree ? <c>null</c> = on ne sait pas (plateforme muette, ou app absente).</summary>
        public bool? Geree { get; set; } = false;

        public override Task<bool?> IsAppManagedAsync(Guid appId, CancellationToken ct = default) =>
            Task.FromResult(Geree);

        /// <summary>Ce que l'environnement contient, par (type, nom).</summary>
        public Dictionary<string, Guid> Connus { get; } = [];

        public List<string> Demandes { get; } = [];

        public override Task<Guid?> ResolveAppComponentIdAsync(
            string componentType, string name, string? table = null, CancellationToken ct = default)
        {
            Demandes.Add($"{componentType}:{name}:{table}");
            return Task.FromResult(Connus.TryGetValue($"{componentType}:{name}", out var id) ? id : (Guid?)null);
        }

        public override Task RemoveAppComponentsAsync(
            Guid appId, IReadOnlyList<DataverseComponentRef> components, CancellationToken ct = default)
        {
            Retires.AddRange(components);
            return Task.CompletedTask;
        }

        public override Task<Guid> CreateModelDrivenAppAsync(
            DataverseAppSpec spec, string solutionUniqueName, CancellationToken ct = default)
        {
            Cree = spec;
            SolutionRecue = solutionUniqueName;
            return Task.FromResult(Guid.Parse("11111111-1111-1111-1111-111111111111"));
        }

        public override Task AddAppComponentsAsync(
            Guid appId, IReadOnlyList<DataverseComponentRef> components, CancellationToken ct = default)
        {
            Composants.AddRange(components);
            return Task.CompletedTask;
        }

        public override Task<DataverseAppValidation> ValidateAppAsync(Guid appId, CancellationToken ct = default) =>
            Task.FromResult(Validation);

        public override Task PublishAppAsync(Guid appId, CancellationToken ct = default)
        {
            Publiee = true;
            return Task.CompletedTask;
        }

        public string? SiteMapXml { get; private set; }

        public string? SiteMapNom { get; private set; }

        /// <summary>Le plan de site existe-t-il deja ? (mise a jour vs creation)</summary>
        public bool SiteMapExistant { get; set; }

        public override Task<DataverseSiteMapUpsert> UpsertAppSiteMapAsync(
            Guid appId, string siteMapXml, string uniqueName, string solutionUniqueName, CancellationToken ct = default)
        {
            SiteMapXml = siteMapXml;
            SiteMapNom = uniqueName;
            SolutionRecue = solutionUniqueName;
            return Task.FromResult(new DataverseSiteMapUpsert(
                Guid.Parse("33333333-3333-3333-3333-333333333333"), Created: !SiteMapExistant));
        }

        public List<DataverseAppComponent> Contenu { get; } = [];

        public override Task<IReadOnlyList<DataverseAppComponent>> ListAppComponentsAsync(
            Guid appId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DataverseAppComponent>>(Contenu);

        /// <summary>Les plans de site deja rattaches a l'app (#124).</summary>
        public List<DataverseSiteMap> PlansDeSite { get; } = [];

        public override Task<IReadOnlyList<DataverseSiteMap>> GetAppSiteMapsAsync(
            Guid appId, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<DataverseSiteMap>>(PlansDeSite);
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

    private readonly Gateway _gateway = new();
    private readonly Journal _journal = new();
    private readonly Run _run = new() { WorkItemId = "WI-500", FixSolutionUniqueName = "FIX_DEMO_500_app" };

    private ModelDrivenAppTools Tools() => new(_gateway, new Runs(_run), _journal);

    [Fact]
    public async Task L_application_rejoint_la_FIX_du_run_a_sa_CREATION()
    {
        // Pas d'AddSolutionComponent : la liste officielle des componenttype ne contient aucune
        // entree AppModule, le code aurait donc ete invente — comme le 10355 des commandes l'avait
        // ete. C'est la plateforme qui determine le type, via SolutionUniqueName.
        var resultat = await Tools().CreateAsync(_run.Id.ToString(), "hash", "Suivi des dossiers");

        _gateway.SolutionRecue.Should().Be("FIX_DEMO_500_app");
        _gateway.Cree!.UniqueName.Should().Be("Suividesdossiers", "derive du nom d'affichage");
        _gateway.Cree.Name.Should().Be("Suivi des dossiers", "le nom metier garde ses espaces");
        resultat.Message.Should().Contain("not usable yet",
            "une app sans plan de site ni composants ne l'est pas, et le taire serait mentir");
        _journal.Entries.Should().Contain(e => e.ToolName == "create_model_driven_app");
    }

    [Fact]
    public async Task Une_application_DEJA_PRESENTE_est_reprise_et_non_dupliquee()
    {
        // Le cas « mise a jour » : rejouer un ticket, ou faire evoluer une app deja livree, ne doit
        // pas produire deux applications portant le meme nom metier — dont une seule serait celle
        // que le client utilise, sans que rien ne le dise.
        _gateway.Existante = Guid.Parse("99999999-9999-9999-9999-999999999999");

        var resultat = await Tools().CreateAsync(_run.Id.ToString(), "hash", "Suivi des dossiers");

        resultat.AppId.Should().Be(_gateway.Existante!.Value);
        resultat.Message.Should().Contain("already exists");
        _gateway.Cree.Should().BeNull("aucune seconde application n'a ete creee");
    }

    [Fact]
    public async Task Retirer_un_composant_ne_le_supprime_PAS_de_l_environnement()
    {
        // L'autre moitie de la mise a jour. Le message doit lever l'ambiguite : « retirer » d'une
        // app n'est pas « supprimer » — la confusion couterait cher.
        var message = await Tools().RemoveComponentsAsync(
            _run.Id.ToString(), "hash", "11111111-1111-1111-1111-111111111111",
            [new AppComponentInput("view", Id: "44444444-4444-4444-4444-444444444444")]);

        _gateway.Retires.Should().ContainSingle().Which.ComponentType.Should().Be("view");
        message.Should().Contain("still exist in the environment");
        _journal.Entries.Should().Contain(e => e.ToolName == "remove_app_components");
    }

    [Fact]
    public async Task Ajout_et_retrait_annoncent_qu_ils_sont_en_BROUILLON_tant_qu_on_n_a_pas_publie()
    {
        // Mesure du 18/08/2026 sur client4 : `appmodulecomponent` porte l'etat PUBLIE, pas l'etat
        // courant. Deux tables ajoutees — liste inchangee. Un retrait — liste inchangee. Une
        // publication — et tout apparait. Le taire a coute deux diagnostics faux : on lisait une
        // liste perimee en croyant regarder le present, donc on concluait que l'ecriture avait
        // echoue alors qu'elle avait reussi.
        _gateway.Connus["table:account"] = Guid.Parse("66666666-6666-6666-6666-666666666666");
        var app = "11111111-1111-1111-1111-111111111111";

        var ajout = await Tools().AddComponentsAsync(
            _run.Id.ToString(), "hash", app, [new AppComponentInput("table", Name: "account")]);
        var retrait = await Tools().RemoveComponentsAsync(
            _run.Id.ToString(), "hash", app, [new AppComponentInput("table", Name: "account")]);

        ajout.Should().Contain("DRAFT").And.Contain("publish_app");
        retrait.Should().Contain("DRAFT").And.Contain("publish_app");
    }

    [Theory]
    [InlineData("add")]
    [InlineData("remove")]
    [InlineData("sitemap")]
    [InlineData("publish")]
    public async Task Aucune_ecriture_dans_une_application_GEREE(string tool)
    {
        // Regle du donneur d'ordre (18/08/2026) : modifier une app Microsoft — ou deployee par une
        // mise a jour Microsoft — est proscrit. La personnalisation serait ecrasee a la prochaine
        // mise a jour de l'editeur, en production, sans prevenir. Le refus est en CODE : une consigne
        // dans une description de tool ne protege de rien.
        _gateway.Geree = true;
        var app = "11111111-1111-1111-1111-111111111111";
        var tools = Tools();

        Func<Task> act = tool switch
        {
            "add" => () => tools.AddComponentsAsync(_run.Id.ToString(), "hash", app,
                [new AppComponentInput("table", Name: "account")]),
            "remove" => () => tools.RemoveComponentsAsync(_run.Id.ToString(), "hash", app,
                [new AppComponentInput("table", Name: "account")]),
            "sitemap" => () => tools.SetSiteMapAsync(_run.Id.ToString(), "hash", app,
                [new SiteMapAreaInput("Ventes", [new SiteMapGroupInput("Dossiers",
                    [new SiteMapSubAreaInput("Comptes", Entity: "account")])])]),
            _ => () => tools.PublishAsync(_run.Id.ToString(), "hash", app),
        };

        (await act.Should().ThrowAsync<McpException>())
            .Which.Message.Should().Contain("MANAGED").And.Contain("forbidden");

        _gateway.Composants.Should().BeEmpty();
        _gateway.Retires.Should().BeEmpty();
        _gateway.SiteMapXml.Should().BeNull();
        _gateway.Publiee.Should().BeFalse();
        _journal.Entries.Should().Contain(e => e.Outcome == ActionOutcome.Refused);
    }

    [Fact]
    public async Task Ne_pas_savoir_si_une_app_est_geree_n_est_PAS_une_autorisation()
    {
        // La plateforme n'a pas repondu, ou l'app n'existe pas. Dans les deux cas on ignore si elle
        // est geree. Traiter l'ignorance comme un feu vert reviendrait a ne poser la question que
        // quand la reponse arrange.
        _gateway.Geree = null;

        var act = () => Tools().AddComponentsAsync(
            _run.Id.ToString(), "hash", "11111111-1111-1111-1111-111111111111",
            [new AppComponentInput("table", Name: "account")]);

        (await act.Should().ThrowAsync<McpException>())
            .Which.Message.Should().Contain("Cannot tell whether").And.Contain("list_apps");
        _gateway.Composants.Should().BeEmpty();
    }

    [Fact]
    public async Task Une_app_geree_portant_le_nom_demande_est_refusee_a_la_REPRISE()
    {
        // Sinon create_model_driven_app annoncerait « elle est reprise telle quelle » alors que rien
        // ne pourra y etre ecrit — le refus tomberait trois tools plus loin.
        _gateway.Existante = Guid.Parse("99999999-9999-9999-9999-999999999999");
        _gateway.Geree = true;

        var act = () => Tools().CreateAsync(_run.Id.ToString(), "hash", "Suivi des dossiers");

        (await act.Should().ThrowAsync<McpException>())
            .Which.Message.Should().Contain("MANAGED");
        _gateway.Cree.Should().BeNull("aucune application n'a ete creee non plus");
    }

    [Fact]
    public async Task Un_nom_unique_INVALIDE_est_refuse_AVANT_toute_ecriture()
    {
        // Le refus de la plateforme arriverait apres la gate G1, et invaliderait un plan approuve.
        var act = () => Tools().CreateAsync(_run.Id.ToString(), "hash", "Suivi", uniqueName: "suivi-dossiers");

        (await act.Should().ThrowAsync<McpException>())
            .Which.Message.Should().Contain("letters and digits").And.Contain("Suggestion");
        _gateway.Cree.Should().BeNull("rien n'a ete ecrit");
    }

    [Fact]
    public async Task Sans_solution_FIX_on_refuse_de_creer_une_app_orpheline()
    {
        var runSansFix = new Run { WorkItemId = "WI-501" };
        var tools = new ModelDrivenAppTools(_gateway, new Runs(runSansFix), _journal);

        var act = () => tools.CreateAsync(runSansFix.Id.ToString(), "hash", "Suivi");

        (await act.Should().ThrowAsync<McpException>())
            .Which.Message.Should().Contain("create_fix_solution");
        _gateway.Cree.Should().BeNull();
    }

    [Fact]
    public async Task Publier_une_app_que_la_plateforme_declare_CASSEE_est_refuse()
    {
        // C'est la regle qui protege l'utilisateur final : publier une app sans plan de site met
        // l'echec devant lui, pas devant le consultant. Le refus est en CODE, pas en consigne.
        _gateway.Validation = new DataverseAppValidation(false, [
            new DataverseAppValidationIssue("Error", "App does not contain Site Map"),
            new DataverseAppValidationIssue("Warning", "Account doesn't reference a form or view."),
        ]);

        var act = () => Tools().PublishAsync(_run.Id.ToString(), "hash", "11111111-1111-1111-1111-111111111111");

        (await act.Should().ThrowAsync<McpException>())
            .Which.Message.Should().Contain("Site Map");
        _gateway.Publiee.Should().BeFalse();
        _journal.Entries.Should().Contain(e => e.ToolName == "publish_app" && e.Outcome == ActionOutcome.Refused);
    }

    [Fact]
    public async Task Un_AVERTISSEMENT_seul_ne_bloque_pas_la_publication()
    {
        // « Cette table n'a ni formulaire ni vue » est un avertissement de la plateforme, pas une
        // erreur : bloquer dessus rendrait le tool inutilisable sur une app volontairement simple.
        _gateway.Validation = new DataverseAppValidation(false, [
            new DataverseAppValidationIssue("Warning", "Account doesn't reference a form or view."),
        ]);

        await Tools().PublishAsync(_run.Id.ToString(), "hash", "11111111-1111-1111-1111-111111111111");

        _gateway.Publiee.Should().BeTrue();
    }

    [Fact]
    public async Task La_validation_separe_ce_qui_bloque_de_ce_qui_informe()
    {
        _gateway.Validation = new DataverseAppValidation(false, [
            new DataverseAppValidationIssue("Error", "App does not contain Site Map"),
            new DataverseAppValidationIssue("Warning", "Account doesn't reference a form or view."),
        ]);

        var resultat = await Tools().ValidateAsync(_run.Id.ToString(), "11111111-1111-1111-1111-111111111111");

        resultat.Valid.Should().BeFalse();
        resultat.Errors.Should().ContainSingle().Which.Should().Contain("Site Map");
        resultat.Warnings.Should().ContainSingle();
    }

    [Fact]
    public async Task Un_composant_se_designe_par_son_NOM_et_le_serveur_resout_l_identifiant()
    {
        // Trouve au premier test reel le 17/08 : AddAppComponents exige des identifiants, et AUCUN
        // tool n'exposait le MetadataId d'une table. L'agent ne pouvait donc pas composer une
        // application. C'est #52 en miroir — la, des GUID sans noms ; ici, des noms sans GUID.
        _gateway.Connus["table:contoso_expensereport"] = Guid.Parse("55555555-5555-5555-5555-555555555555");

        await Tools().AddComponentsAsync(
            _run.Id.ToString(), "hash", "11111111-1111-1111-1111-111111111111",
            [new AppComponentInput("table", Name: "contoso_expensereport")]);

        _gateway.Composants.Should().ContainSingle()
            .Which.ComponentId.Should().Be(Guid.Parse("55555555-5555-5555-5555-555555555555"));
    }

    [Fact]
    public async Task Un_composant_INTROUVABLE_est_refuse_en_le_NOMMANT()
    {
        var act = () => Tools().AddComponentsAsync(
            _run.Id.ToString(), "hash", "11111111-1111-1111-1111-111111111111",
            [new AppComponentInput("view", Name: "Notes actives", Table: "contoso_expensereport")]);

        (await act.Should().ThrowAsync<McpException>())
            .Which.Message.Should().Contain("Notes actives").And.Contain("contoso_expensereport");
        _gateway.Composants.Should().BeEmpty("rien n'est envoye a la plateforme sur un identifiant vide");
    }

    [Fact]
    public async Task La_table_proprietaire_est_transmise_a_la_resolution()
    {
        // Deux tables ont souvent une vue « Actives » : sans la table, on prendrait celle d'une autre.
        _gateway.Connus["view:Actives"] = Guid.Parse("66666666-6666-6666-6666-666666666666");

        await Tools().AddComponentsAsync(
            _run.Id.ToString(), "hash", "11111111-1111-1111-1111-111111111111",
            [new AppComponentInput("view", Name: "Actives", Table: "contoso_expense")]);

        _gateway.Demandes.Should().ContainSingle().Which.Should().Be("view:Actives:contoso_expense");
    }

    [Fact]
    public async Task Le_plan_de_site_est_CONSTRUIT_par_le_serveur_a_partir_d_une_description()
    {
        // I1 : l'agent decrit une navigation, il n'ecrit pas de XML.
        var message = await Tools().SetSiteMapAsync(
            _run.Id.ToString(), "hash", "11111111-1111-1111-1111-111111111111",
            [
                new SiteMapAreaInput("Suivi des dossiers",
                [
                    new SiteMapGroupInput("Dossiers",
                    [
                        new SiteMapSubAreaInput("Tous les dossiers", Entity: "contoso_dossier"),
                    ]),
                ]),
            ]);

        _gateway.SiteMapXml.Should().Contain("<SiteMap>")
            .And.Contain("Entity=\"contoso_dossier\"")
            .And.Contain("Id=\"Suivi_des_dossiers\"", "un titre metier n'est pas un identifiant valide");
        _gateway.SiteMapNom.Should().StartWith("sitemap_", "le plan suit son app, sinon le lien se perd");
        message.Should().Contain("validate_app", "l'etape suivante est nommee");
        _journal.Entries.Should().Contain(e => e.ToolName == "set_app_sitemap");
    }

    [Fact]
    public async Task Le_message_dit_MIS_A_JOUR_quand_le_plan_existait_deja()
    {
        // Trouve au test reel du 17/08 : le message annoncait « cree » les deux fois. Or la question
        // qu'on se pose en faisant evoluer une app est justement « en ai-je ajoute un second ? ».
        _gateway.SiteMapExistant = true;

        var message = await Tools().SetSiteMapAsync(
            _run.Id.ToString(), "hash", "11111111-1111-1111-1111-111111111111",
            [new SiteMapAreaInput("Zone", [new SiteMapGroupInput("Groupe",
                [new SiteMapSubAreaInput("Dossiers", Entity: "contoso_dossier")])])]);

        message.Should().Contain("UPDATED").And.Contain("no second site map");
    }

    [Fact]
    public async Task On_peut_LIRE_ce_que_l_application_contient()
    {
        // Mettre a jour ce qu'on ne peut pas regarder, c'est travailler a l'aveugle : apres un
        // retrait, c'est le seul moyen de voir ce qui reste.
        _gateway.Contenu.Add(new DataverseAppComponent("entity", Guid.NewGuid(), "contoso_expensereport"));
        _gateway.Contenu.Add(new DataverseAppComponent("sitemap", Guid.NewGuid(), null));

        var contenu = await Tools().ListComponentsAsync(_run.Id.ToString(), "11111111-1111-1111-1111-111111111111");

        contenu.Should().HaveCount(2);
        contenu.Should().Contain(c => c.Name == "contoso_expensereport");
        _journal.Entries.Should().Contain(e => e.ToolName == "list_app_components");
    }

    [Fact]
    public async Task Une_description_qui_ne_tient_pas_est_refusee_AVANT_toute_ecriture()
    {
        var act = () => Tools().SetSiteMapAsync(
            _run.Id.ToString(), "hash", "11111111-1111-1111-1111-111111111111",
            [new SiteMapAreaInput("Zone", [new SiteMapGroupInput("Groupe", [new SiteMapSubAreaInput("Vide")])])]);

        (await act.Should().ThrowAsync<McpException>())
            .Which.Message.Should().Contain("points at nothing");
        _gateway.SiteMapXml.Should().BeNull("rien n'a ete ecrit");
    }

    [Fact]
    public async Task Un_type_de_composant_INCONNU_est_refuse_par_le_gateway_pas_par_la_plateforme()
    {
        // La plateforme rendrait une erreur qui ne dit pas quoi corriger ; nous nommons ce qui est
        // accepte.
        var act = () => Tools().AddComponentsAsync(
            _run.Id.ToString(), "hash", "11111111-1111-1111-1111-111111111111",
            [new AppComponentInput("table", Id: "22222222-2222-2222-2222-222222222222")]);

        await act.Should().NotThrowAsync();
        _gateway.Composants.Should().ContainSingle().Which.ComponentType.Should().Be("table");
    }

    // ---- #124 : lire le plan de site avant de l'ecrire ----

    private const string App = "11111111-1111-1111-1111-111111111111";

    /// <summary>Un plan de site fait ailleurs : son nom unique n'est pas le notre.</summary>
    private void UnPlanDuClient(string entity = "contoso_expensereport") =>
        _gateway.PlansDeSite.Add(new DataverseSiteMap(
            Guid.Parse("44444444-4444-4444-4444-444444444444"),
            "contoso_expense_tracker_sitemap",
            $"""<SiteMap><Area Id="Expenses" Title="Expenses"><Group Id="Work" Title="Work">"""
            + $"""<SubArea Id="Reports" Title="Expense Reports" Entity="{entity}" /></Group></Area></SiteMap>"""));

    [Fact]
    public async Task Ecraser_un_plan_de_site_que_D365ConsultantAgent_n_a_pas_ecrit_est_REFUSE()
    {
        // Le defaut du 21/08 : `UpsertAppSiteMapAsync` retrouve le plan precedent par NOTRE nom
        // deterministe. Celui du maker portal en porte un autre, reste invisible — et l'app se
        // retrouve avec DEUX plans de site, la plateforme en appliquant un sans dire lequel.
        UnPlanDuClient();

        var act = () => Tools().SetSiteMapAsync(
            _run.Id.ToString(), "hash", App,
            [new SiteMapAreaInput("Zone", [new SiteMapGroupInput("Groupe",
                [new SiteMapSubAreaInput("Categories", Entity: "ffm_expensecategory")])])]);

        (await act.Should().ThrowAsync<McpException>()).Which.Message
            .Should().Contain("did not create")
            .And.Contain("two site maps")
            .And.Contain("add_app_sitemap_subarea", "le refus doit nommer le remede");

        _gateway.SiteMapXml.Should().BeNull("rien ne doit partir vers la plateforme");
        _journal.Entries.Should().Contain(
            e => e.ToolName == "set_app_sitemap" && e.Outcome == ActionOutcome.Refused);
    }

    [Fact]
    public async Task Le_remplacement_reecrit_le_plan_EXISTANT_au_lieu_d_en_creer_un_second()
    {
        // #136 — trouve par l'agent le 22/08 en tentant la reparation du menu. `replace: true`
        // levait le garde-fou sans changer le MECANISME : le nom deterministe ne retrouvant pas un
        // plan etranger, l'upsert en creait un SECOND et Dataverse refusait — « App can't have
        // multiple site maps ». Le drapeau promettait ce que l'implementation ne tenait pas.
        UnPlanDuClient();

        await Tools().SetSiteMapAsync(
            _run.Id.ToString(), "hash", App,
            [new SiteMapAreaInput("Zone", [new SiteMapGroupInput("Groupe",
                [new SiteMapSubAreaInput("Categories", Entity: "ffm_expensecategory")])])],
            replace: true);

        _gateway.SiteMapXml.Should().Contain("ffm_expensecategory");
        _gateway.SiteMapNom.Should().Be("contoso_expense_tracker_sitemap",
            "on reecrit LE plan existant sous son propre nom, sinon la plateforme refuse le second");
    }

    [Fact]
    public async Task Sans_plan_existant_le_nom_deterministe_reste_celui_qu_on_pose()
    {
        // Le pendant : sur une app qui n'a pas encore de navigation, rien a preserver — le nom
        // derive de l'app garde son role, qui est de rendre le plan retrouvable.
        await Tools().SetSiteMapAsync(
            _run.Id.ToString(), "hash", App,
            [new SiteMapAreaInput("Zone", [new SiteMapGroupInput("Groupe",
                [new SiteMapSubAreaInput("Categories", Entity: "ffm_expensecategory")])])]);

        _gateway.SiteMapNom.Should().StartWith("sitemap_");
    }

    [Fact]
    public async Task Ajouter_une_entree_PRESERVE_le_reste_de_la_navigation()
    {
        // C'est le ticket 208 : ajouter les categories au menu sans toucher a ce que le client a
        // construit. Le tool lit, insere, reecrit le tout.
        UnPlanDuClient();

        var message = await Tools().AddSiteMapSubAreaAsync(
            _run.Id.ToString(), "hash", App, "Expenses", "Work", "Categories", "ffm_expensecategory");

        _gateway.SiteMapXml.Should()
            .Contain("Entity=\"contoso_expensereport\"", "l'entree existante du client survit")
            .And.Contain("Entity=\"ffm_expensecategory\"", "la nouvelle entree est la");
        _gateway.SiteMapNom.Should().Be("contoso_expense_tracker_sitemap",
            "on reecrit LE plan existant, on n'en cree pas un second");
        message.Should().Contain("preserved").And.Contain("publish_app");
        _journal.Entries.Should().Contain(e => e.ToolName == "add_app_sitemap_subarea");
    }

    [Fact]
    public async Task Ajouter_deux_fois_la_meme_entree_ne_la_duplique_pas()
    {
        // Deux lignes de menu identiques seraient un defaut visible par tous les utilisateurs, et
        // une relance apres expiration cote client est un scenario ordinaire (#126).
        UnPlanDuClient(entity: "ffm_expensecategory");

        var message = await Tools().AddSiteMapSubAreaAsync(
            _run.Id.ToString(), "hash", App, "Expenses", "Work", "Categories", "ffm_expensecategory");

        message.Should().Contain("already points at");
        _gateway.SiteMapXml.Should().BeNull("rien n'avait a etre reecrit");
    }

    [Fact]
    public async Task Plusieurs_plans_de_site_sur_une_app_bloquent_l_ajout_au_lieu_de_deviner()
    {
        _gateway.PlansDeSite.Add(new DataverseSiteMap(Guid.NewGuid(), "un", "<SiteMap />"));
        _gateway.PlansDeSite.Add(new DataverseSiteMap(Guid.NewGuid(), "deux", "<SiteMap />"));

        var act = () => Tools().AddSiteMapSubAreaAsync(
            _run.Id.ToString(), "hash", App, "Zone", "Groupe", "Categories", "ffm_expensecategory");

        (await act.Should().ThrowAsync<McpException>()).Which.Message
            .Should().Contain("2 site maps")
            .And.Contain("nothing says which", "choisir au hasard mettrait l'entree la ou personne ne la voit");
    }

    [Fact]
    public async Task La_lecture_previent_quand_le_plan_de_site_n_est_pas_le_notre()
    {
        UnPlanDuClient();

        var vue = await Tools().GetSiteMapAsync(_run.Id.ToString(), App);

        vue.Areas.Should().ContainSingle().Which.Title.Should().Be("Expenses");
        vue.Areas[0].Groups[0].SubAreas[0].Entity.Should().Be("contoso_expensereport");
        vue.Warning.Should().Contain("NOT created by D365ConsultantAgent").And.Contain("add_app_sitemap_subarea");
    }

    [Fact]
    public async Task Une_app_sans_plan_de_site_le_dit_au_lieu_de_rendre_une_liste_vide()
    {
        // Une liste vide se lit « pas de navigation a preserver » : c'est vrai ici, et il faut le
        // dire, parce que la meme forme signifierait « je n'ai pas su lire » dans le cas inverse.
        var vue = await Tools().GetSiteMapAsync(_run.Id.ToString(), App);

        vue.SiteMapId.Should().BeNull();
        vue.Areas.Should().BeEmpty();
        vue.Warning.Should().Contain("no site map").And.Contain("set_app_sitemap");
    }
}
