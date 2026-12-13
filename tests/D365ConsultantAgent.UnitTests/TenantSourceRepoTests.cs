using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Dataverse;
using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// F-707 : les dépôts de code source à indexer sont ceux **du client**. Ils venaient de
/// <c>D365ConsultantAgent:CodeIndex:Repos</c>, une configuration d'**hôte** : sur une instance multi-client,
/// chacun voyait les dépôts du serveur et jamais les siens — le dernier composant resté au niveau
/// hôte dans une architecture devenue multi-client partout ailleurs.
/// </summary>
public class TenantSourceRepoTests
{
    private sealed class Secrets : ISecretResolver
    {
        public string? Resolve(string secretRef) => "pat-du-client";
    }

    private static string Json(string ado) => "{\"ado\":{" + ado + "}}";

    private const string Base =
        "\"orgUrl\":\"https://dev.azure.com/contoso\",\"project\":\"TMA\","
        + "\"repo\":\"customizations\",\"patSecretRef\":\"Ado:Pat\"";

    private static IReadOnlyList<SourceRepo> Repos(string ado) =>
        new TenantSourceRepoProvider(Json(ado), new Secrets()).GetSourceRepos();

    [Fact]
    public void Several_source_repos_can_be_declared()
    {
        // Le donneur d'ordre a demandé la sélection multiple : un client sépare souvent plugins et
        // web resources, parfois par équipe.
        var repos = Repos(Base + ",\"sourceRepos\":[{\"repo\":\"plugins\",\"branch\":\"develop\"},{\"repo\":\"webresources\"}]");

        repos.Should().HaveCount(2);
        repos[0].Should().Be(new SourceRepo("plugins", "develop"));
        repos[1].Should().Be(new SourceRepo("webresources", "main"), "main est la branche par défaut");
    }

    [Fact]
    public void A_bare_repository_name_is_accepted()
    {
        // La console écrit des objets, mais un nom seul doit rester lisible et modifiable à la main.
        Repos(Base + ",\"sourceRepos\":[\"plugins\"]")
            .Should().ContainSingle().Which.Should().Be(new SourceRepo("plugins", "main"));
    }

    [Fact]
    public void The_same_repository_and_branch_is_never_indexed_twice()
    {
        // Indexer deux fois le même contenu doublerait les enregistrements de connaissance sans
        // rien apporter — et fausserait les recherches par pertinence.
        Repos(Base + ",\"sourceRepos\":[\"plugins\",{\"repo\":\"Plugins\",\"branch\":\"MAIN\"},{\"repo\":\"plugins\",\"branch\":\"dev\"}]")
            .Should().BeEquivalentTo([new SourceRepo("plugins", "main"), new SourceRepo("plugins", "dev")]);
    }

    [Fact]
    public void A_malformed_entry_is_skipped_without_breaking_delivery()
    {
        // L'indexation et la livraison partagent la même section de connexion : un tableau mal saisi
        // ne doit pas couper la livraison, qui n'a rien à voir avec elle.
        var connection = TenantConnectionsReader.ReadAdo(
            Json(Base + ",\"sourceRepos\":[{\"branch\":\"main\"},\"\",{\"repo\":\"plugins\"}]"), new Secrets());

        connection.Should().NotBeNull("la connexion de livraison reste exploitable");
        connection!.Repo.Should().Be("customizations");
        connection.SourceRepos.Should().ContainSingle().Which.Repo.Should().Be("plugins");
    }

    [Fact]
    public void A_client_without_declared_repositories_falls_back_to_the_host_configuration()
    {
        // Zéro régression pour le mono-client historique : rien de déclaré → l'indexation retombe
        // sur la configuration d'instance plutôt que d'échouer.
        Repos(Base).Should().BeEmpty();
        new TenantSourceRepoProvider(null, new Secrets()).GetSourceRepos().Should().BeEmpty();
    }

    [Fact]
    public void One_client_never_sees_another_client_repositories()
    {
        // L'isolation ne tient pas à un filtre : chaque fournisseur est construit à partir de la
        // ConnectionsJson d'UN tenant, résolue par requête. Il n'existe aucun chemin par lequel les
        // dépôts d'un client pourraient apparaître chez un autre.
        var a = Repos(Base + ",\"sourceRepos\":[\"plugins-client-a\"]");
        var b = Repos(Base + ",\"sourceRepos\":[\"plugins-client-b\"]");

        a.Should().ContainSingle().Which.Repo.Should().Be("plugins-client-a");
        b.Should().ContainSingle().Which.Repo.Should().Be("plugins-client-b");
        a.Should().NotIntersectWith(b);
    }
}
