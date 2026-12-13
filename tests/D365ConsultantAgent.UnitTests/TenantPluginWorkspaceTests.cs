using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// F-707 incrément 3 : la copie de travail du pipeline plugin venait de
/// <c>D365ConsultantAgent:Plugins:RepoPath</c>, un chemin **unique** de configuration d'hôte. Sur une instance
/// multi-client, tous les clients écrivaient donc au même endroit — une branche de plugin créée pour
/// un client pouvait atterrir, et être livrée, dans le dépôt d'un autre.
/// </summary>
public class TenantPluginWorkspaceTests
{
    private sealed class Sources(params SourceRepo[] repos) : ISourceRepoProvider
    {
        public IReadOnlyList<SourceRepo> GetSourceRepos() => repos;
    }

    private sealed class RecordingTracker : WorkTrackerStub
    {
        public List<(string Url, string? Branch)> Clones { get; } = [];

        /// <summary>Ce que le pipeline a demandé : rafraîchir, ou repartir de zéro.</summary>
        public List<bool> Discards { get; } = [];

        public override Task<string> CloneOrUpdateRepoAsync(string repoUrl, string? branch = null, bool discardLocalChanges = true, CancellationToken ct = default)
        {
            Clones.Add((repoUrl, branch));
            Discards.Add(discardLocalChanges);
            // Le vrai WorkTracker dérive le dossier local de l'URL : on reproduit cette propriété,
            // c'est elle qui porte l'isolation.
            return Task.FromResult($"/copies/{repoUrl.GetHashCode():x8}");
        }
    }

    private static AdoOptions Ado(string org = "https://dev.azure.com/contoso", string project = "TMA") =>
        new() { OrgUrl = org, Project = project, Repo = "customizations", Pat = "pat" };

    private sealed class Delivery(string? repo) : IDeliveryRepoProvider
    {
        public DeliveryRepo? GetDeliveryRepo() => repo is null ? null : new DeliveryRepo(repo);
    }

    private static TenantPluginWorkspace Workspace(
        ISourceRepoProvider sources, IWorkTracker tracker, AdoOptions? ado = null, string? hostPath = null,
        IDeliveryRepoProvider? delivery = null) =>
        new(sources, tracker, ado ?? Ado(), new PluginPipelineOptions { RepoPath = hostPath }, delivery);

    [Fact]
    public async Task The_working_copy_is_the_client_own_source_repository()
    {
        var tracker = new RecordingTracker();
        var workspace = Workspace(new Sources(new SourceRepo("plugins", "develop")), tracker);

        await workspace.GetWorkingCopyAsync();

        tracker.Clones.Should().ContainSingle().Which.Should()
            .Be(("https://dev.azure.com/contoso/TMA/_git/plugins", "develop"));
    }

    [Fact]
    public async Task Two_clients_never_share_a_working_copy()
    {
        // L'isolation ne tient pas à un filtre : chaque client a son organisation, son projet et son
        // dépôt, donc une URL distincte, donc un dossier local distinct.
        var tracker = new RecordingTracker();

        var a = await Workspace(new Sources(new SourceRepo("plugins", "main")), tracker,
            Ado("https://dev.azure.com/client-a", "TMA")).GetWorkingCopyAsync();
        var b = await Workspace(new Sources(new SourceRepo("plugins", "main")), tracker,
            Ado("https://dev.azure.com/client-b", "TMA")).GetWorkingCopyAsync();

        a.Should().NotBe(b, "une branche de plugin ne doit jamais pouvoir atterrir chez un autre client");
        tracker.Clones.Select(c => c.Url).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task The_delivery_repository_is_excluded_never_chosen()
    {
        // #83. Avant : `declared[0]`, donc un RANG portait l'information « ici vivent les plugins »,
        // que personne n'avait écrite. Sur client4 le premier déclaré était le dépôt de LIVRAISON :
        // le plugin serait parti dedans, et rien n'aurait échoué. La règle ne devine rien — elle lit
        // le dépôt de livraison, qui est configuré à part, et l'exclut.
        var tracker = new RecordingTracker();
        var workspace = Workspace(
            new Sources(new SourceRepo("customizations-demo2", "main"), new SourceRepo("plugins", "main")),
            tracker,
            delivery: new Delivery("customizations-demo2"));

        await workspace.GetWorkingCopyAsync();

        tracker.Clones.Should().ContainSingle().Which.Url.Should().EndWith("/_git/plugins");
        workspace.SelectedRepo.Should().Be("plugins", "l'agent doit savoir où il écrit, pas le supposer");
    }

    [Fact]
    public async Task An_ambiguous_configuration_is_refused_and_names_the_candidates()
    {
        // Deux candidats hors livraison : la configuration ne répond pas à la question. En choisir un
        // rendrait la mauvaise cible avec l'assurance de la bonne — le refus, lui, se corrige.
        var tracker = new RecordingTracker();
        var workspace = Workspace(
            new Sources(new SourceRepo("plugins-a", "main"), new SourceRepo("plugins-b", "main")),
            tracker,
            delivery: new Delivery("livraison"));

        var acte = () => workspace.GetWorkingCopyAsync();

        var erreur = await acte.Should().ThrowAsync<PluginPipelineException>();
        erreur.Which.Message.Should().Contain("plugins-a").And.Contain("plugins-b");
        tracker.Clones.Should().BeEmpty("rien ne doit être cloné tant que la cible est incertaine");
    }

    [Fact]
    public async Task A_single_declared_repository_is_used_even_when_it_is_also_the_delivery_repository()
    {
        // Zéro régression, et cas légitime : un client peut livrer dans son propre dépôt de sources.
        // Il n'y a alors pas d'autre candidat à proposer — refuser serait gratuit.
        var tracker = new RecordingTracker();
        var workspace = Workspace(
            new Sources(new SourceRepo("monorepo", "main")), tracker, delivery: new Delivery("monorepo"));

        await workspace.GetWorkingCopyAsync();

        tracker.Clones.Should().ContainSingle().Which.Url.Should().EndWith("/_git/monorepo");
    }

    [Fact]
    public async Task Every_declared_repository_being_the_delivery_one_falls_back_instead_of_blocking()
    {
        var tracker = new RecordingTracker();
        var workspace = Workspace(
            new Sources(new SourceRepo("livraison", "main"), new SourceRepo("livraison", "release")),
            tracker,
            delivery: new Delivery("livraison"));

        await workspace.GetWorkingCopyAsync();

        tracker.Clones.Should().ContainSingle().Which.Branch.Should().Be("main");
    }

    [Fact]
    public async Task Nothing_declared_and_no_host_path_gives_an_actionable_refusal()
    {
        var act = () => Workspace(new Sources(), new RecordingTracker()).GetWorkingCopyAsync();

        var error = await act.Should().ThrowAsync<PluginPipelineException>();
        error.Which.Message.Should().Contain("console")
            .And.Contain("consultant's workstation", "le pipeline plugin ne tourne pas sur le serveur hébergé");
    }

    [Fact]
    public async Task An_incomplete_azure_devops_connection_is_refused_before_any_clone()
    {
        var tracker = new RecordingTracker();
        var workspace = Workspace(new Sources(new SourceRepo("plugins", "main")), tracker, new AdoOptions());

        var act = () => workspace.GetWorkingCopyAsync();

        await act.Should().ThrowAsync<PluginPipelineException>();
        tracker.Clones.Should().BeEmpty("rien ne doit être cloné à partir d'une connexion incomplète");
    }

    [Fact]
    public async Task A_clone_url_given_by_the_server_is_used_as_is()
    {
        // ADR-016 : sur un poste consultant, AdoOptions est VIDE — ni organisation, ni projet, ni
        // secret. Sans l'URL fournie par le serveur, le pipeline plugin s'arretait au premier appel.
        // Constate le 30/07/2026 en preparant T5.
        var tracker = new RecordingTracker();
        var workspace = Workspace(
            new Sources(new SourceRepo("plugins", "develop", "https://dev.azure.com/acme/TMA/_git/plugins")),
            tracker,
            ado: new AdoOptions());

        await workspace.GetWorkingCopyAsync();

        tracker.Clones.Should().ContainSingle().Which
            .Should().Be(("https://dev.azure.com/acme/TMA/_git/plugins", "develop"));
    }

    [Fact]
    public async Task Without_a_clone_url_the_direct_mode_still_composes_it()
    {
        // Zero regression : le developpement de D365ConsultantAgent lui-meme garde le comportement d'origine.
        var tracker = new RecordingTracker();
        var workspace = Workspace(new Sources(new SourceRepo("plugins", "main")), tracker);

        await workspace.GetWorkingCopyAsync();

        tracker.Clones.Should().ContainSingle().Which.Url
            .Should().Be("https://dev.azure.com/contoso/TMA/_git/plugins");
    }

    [Fact]
    public async Task An_empty_connection_and_no_url_says_where_to_look()
    {
        // Le message doit designer la CAUSE cote poste : sans GovernanceUrl, le serveur ne fournit
        // rien, et l'ancien libelle envoyait chercher une connexion Azure DevOps sur la machine.
        var workspace = Workspace(new Sources(new SourceRepo("plugins", "main")), new RecordingTracker(),
            ado: new AdoOptions());

        var acte = () => workspace.GetWorkingCopyAsync();

        (await acte.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("GovernanceUrl");
    }

    [Fact]
    public async Task The_working_copy_is_refreshed_never_reset()
    {
        // Le defaut du 03/08/2026. `GetWorkingCopyAsync` faisait un `reset --hard origin/<source>`
        // A CHAQUE appel : enchainer scaffold, commit et build ramenait donc la branche du ticket
        // sur la branche source et effacait l'etape precedente. Et pour un consultant qui vient de
        // pousser depuis Visual Studio, cela ecrasait du travail DEJA PUBLIE.
        //
        // Reste invisible tant que le depot d'essai est vierge : sans `origin/main`, le recalage
        // ne s'execute pas. C'est exactement ce qui nous l'a cache.
        var tracker = new RecordingTracker();
        var workspace = Workspace(new Sources(new SourceRepo("plugins", "main")), tracker);

        await workspace.GetWorkingCopyAsync();

        tracker.Discards.Should().ContainSingle().Which
            .Should().BeFalse("la copie porte du travail en cours : la rafraichir, jamais la recaler");
    }
}
