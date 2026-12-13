using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// #68 — la destination d'une livraison est celle <b>du client</b>, jamais un chemin d'hôte partagé.
///
/// <para>Trouvé le 03/08/2026 en livrant T5. Le symptôme était « Git snapshots are disabled » sur le
/// serveur hébergé ; la cause allait plus loin. La destination des snapshots était
/// <c>D365ConsultantAgent:Snapshots:RepoPath</c>, <b>un seul chemin pour tous les clients</b> — exactement le
/// défaut F-707 déjà corrigé pour les dépôts de sources, resté en place du côté livraison.</para>
///
/// <para>Le déplacer tel quel sur le poste consultant l'aurait aggravé plutôt que corrigé : un
/// consultant sert plusieurs clients dans la même journée, et la FIX de l'un se serait déposée dans
/// le dépôt de l'autre. <b>L'isolation ne repose donc pas sur un filtre mais sur l'URL</b> : dépôts
/// distincts, dossiers locaux distincts, aucun chemin de partage possible.</para>
/// </summary>
public class TenantSnapshotWorkspaceTests
{
    private sealed class UnDepot(DeliveryRepo? repo) : IDeliveryRepoProvider
    {
        public DeliveryRepo? GetDeliveryRepo() => repo;
    }

    private sealed class TrackerEspion : WorkTrackerStub
    {
        public List<(string Url, string? Branch, bool Discard)> Clones { get; } = [];

        public override Task<string> CloneOrUpdateRepoAsync(
            string repoUrl, string? branch = null, bool discardLocalChanges = true, CancellationToken ct = default)
        {
            Clones.Add((repoUrl, branch, discardLocalChanges));
            return Task.FromResult(Path.Combine(Path.GetTempPath(), "copie", Uri.EscapeDataString(repoUrl)));
        }
    }

    private static (TenantSnapshotWorkspace Workspace, TrackerEspion Tracker) Creer(
        DeliveryRepo? repo, AdoOptions? ado = null, string? repoPath = null, bool hoteSaitCloner = true)
    {
        var tracker = new TrackerEspion();
        return (new TenantSnapshotWorkspace(
            new UnDepot(repo), tracker, ado ?? new AdoOptions(),
            new SnapshotOptions { RepoPath = repoPath }, () => hoteSaitCloner),
            tracker);
    }

    [Fact]
    public async Task The_url_given_by_the_server_is_used_as_is()
    {
        // Sur un poste, l'URL vient du serveur : le poste n'a ni organisation, ni projet (ADR-016).
        var (workspace, tracker) = Creer(new DeliveryRepo(
            "customizations-demo2", "main", "https://dev.azure.com/org/D365ConsultantAgentTest2/_git/customizations-demo2"));

        await workspace.GetWorkingCopyAsync();

        tracker.Clones.Should().ContainSingle().Which.Url
            .Should().Be("https://dev.azure.com/org/D365ConsultantAgentTest2/_git/customizations-demo2");
    }

    [Fact]
    public async Task The_working_copy_is_refreshed_never_reset()
    {
        // Même règle que pour les sources (#65) : les snapshots s'empilent d'un appel à l'autre,
        // et recaler la copie effacerait le précédent.
        var (workspace, tracker) = Creer(new DeliveryRepo("demo", "main", "https://exemple/_git/demo"));

        await workspace.GetWorkingCopyAsync();

        tracker.Clones.Should().ContainSingle().Which.Discard
            .Should().BeFalse("la copie porte les snapshots déjà déposés");
    }

    [Fact]
    public async Task Two_clients_never_share_a_working_copy()
    {
        // Le cœur du défaut. Deux clients, deux dépôts, donc deux dossiers — sans qu'aucun filtre
        // n'ait à être écrit ni respecté.
        var (a, trackerA) = Creer(new DeliveryRepo("demo-a", "main", "https://exemple/ClientA/_git/demo-a"));
        var (b, trackerB) = Creer(new DeliveryRepo("demo-b", "main", "https://exemple/ClientB/_git/demo-b"));

        var copieA = await a.GetWorkingCopyAsync();
        var copieB = await b.GetWorkingCopyAsync();

        copieA.Should().NotBe(copieB);
        trackerA.Clones[0].Url.Should().NotBe(trackerB.Clones[0].Url);
    }

    [Fact]
    public void Nothing_declared_and_no_host_path_means_disabled()
    {
        // Désactivé plutôt qu'un repli silencieux : livrer dans un dépôt qu'on n'a pas choisi est
        // pire que ne pas livrer.
        Creer(null).Workspace.Enabled.Should().BeFalse();
    }

    [Fact]
    public async Task A_client_without_a_declared_repo_gets_an_actionable_refusal()
    {
        var (workspace, _) = Creer(null, repoPath: "  ");

        var act = () => workspace.GetWorkingCopyAsync();

        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("console", "c'est là que le dépôt de livraison d'un client se déclare");
        message.Should().Contain("ni git ni pac", "et c'est la question qui a coûté le plus de temps le 03/08");
    }

    [Fact]
    public async Task Without_a_clone_url_the_instance_connection_is_never_borrowed()
    {
        // Le piège déjà rencontré côté sources : retomber sur l'organisation de l'hôte, c'est la
        // connexion d'un client qui en désigne un autre. On refuse au lieu de deviner.
        var (workspace, _) = Creer(new DeliveryRepo("demo"), new AdoOptions());

        var act = () => workspace.GetWorkingCopyAsync();

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("GovernanceUrl");
    }

    [Fact]
    public void A_declared_repo_on_a_host_without_git_is_not_a_working_copy()
    {
        // Le serveur hébergé connaît le dépôt de livraison de chaque client et ne peut pourtant pas
        // le cloner : son conteneur n'a ni git ni pac (mesuré par get_server_info le 03/08/2026).
        //
        // Confondre « un dépôt est déclaré » et « cet hôte sait cloner » l'aurait envoyé tenter un
        // clonage impossible, alors qu'il a une autre voie : pousser le rapport par l'API REST.
        // C'est une régression que ce correctif a failli introduire en rendant le dépôt résoluble.
        var (workspace, _) = Creer(new DeliveryRepo("demo", "main", "https://exemple/_git/demo"), hoteSaitCloner: false);

        workspace.Enabled.Should().BeFalse("connaître le dépôt ne suffit pas : encore faut-il savoir le cloner");
    }

    [Fact]
    public void A_host_path_already_on_disk_needs_nothing_else()
    {
        // Il existe deja, donc quelqu'un l'a clone : la sonde n'a rien a dire ici.
        Creer(null, repoPath: @"C:\copies\demo", hoteSaitCloner: false).Workspace.Enabled.Should().BeTrue();
    }
}
