using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Dataverse;
using D365ConsultantAgent.Jobs;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// F-701 (volet ADO) : la livraison Azure DevOps doit viser le dépôt/PAT DU TENANT, pas ceux de
/// l'hôte. Ces tests verrouillent la décision de routage (le bug trouvé sur env-test2 : la PR
/// partait sur le dépôt d'instance au lieu de celui du client).
/// </summary>
public class TenantAdoResolverTests
{
    private static ISecretResolver Secrets(params (string Key, string Value)[] entries) =>
        new ConfigurationSecretResolver(
            new ConfigurationBuilder().AddInMemoryCollection(entries.ToDictionary(e => e.Key, e => (string?)e.Value)).Build());

    private static readonly AdoOptions Instance = new()
    {
        OrgUrl = "https://dev.azure.com/host", Project = "HostProject", Repo = "host-repo", Pat = "host-pat",
        TargetBranch = "main", DeliveryState = "À valider",
    };

    [Fact]
    public async Task A_tenant_with_its_own_ado_connection_routes_to_its_repo_and_pat()
    {
        const string json = """
            {"ado":{"orgUrl":"https://dev.azure.com/acme","project":"TMA","repo":"acme-custos","patSecretRef":"Tenants:acme:AdoPat"}}
            """;

        var ado = TenantAdoResolver.Resolve(json, Instance, Secrets(("Tenants:acme:AdoPat", "acme-pat")));

        ado.OrgUrl.Should().Be("https://dev.azure.com/acme");
        ado.Project.Should().Be("TMA");
        ado.Repo.Should().Be("acme-custos");
        // Proposition #33 (incrément 2) : le pointeur voyage, la valeur est résolue à l'appel.
        ado.Pat.Should().BeNull("la valeur ne circule pas dans les couches hautes (I9)");
        (await ado.GetPatAsync()).Should().Be("acme-pat");
        ado.TargetBranch.Should().Be("main", "not carried by the connection JSON → inherited from instance");
        ado.DeliveryState.Should().Be("À valider");
    }

    [Fact]
    public void A_tenant_can_carry_its_own_target_branch_and_delivery_state()
    {
        // F-704 : le template de process du client peut différer de l'hôte (« Resolved » n'existe
        // pas partout) → la connexion porte ces réglages, sinon héritage instance.
        const string json = """
            {"ado":{"orgUrl":"https://dev.azure.com/acme","project":"TMA","repo":"acme-custos","patSecretRef":"P","targetBranch":"master","deliveryState":"Terminé"}}
            """;

        var ado = TenantAdoResolver.Resolve(json, Instance, Secrets(("P", "pat")));

        ado.TargetBranch.Should().Be("master", "porté par la connexion du tenant");
        ado.DeliveryState.Should().Be("Terminé");
    }

    [Fact]
    public void A_tenant_without_an_ado_connection_falls_back_to_the_instance()
    {
        // Zéro régression : pas de section ado, ou pas de connexion du tout → connexion d'instance.
        TenantAdoResolver.Resolve("""{"dataverse":{"url":"x"}}""", Instance, Secrets())
            .Should().BeSameAs(Instance);
        TenantAdoResolver.Resolve(null, Instance, Secrets()).Should().BeSameAs(Instance);
    }

    [Fact]
    public async Task An_unresolvable_tenant_pat_no_longer_borrows_the_instance_identity()
    {
        // **Changement de comportement assumé (28/07)**. Avant, un pointeur de PAT irrésoluble faisait
        // retomber le tenant sur le PAT d'INSTANCE : il écrivait alors dans Azure DevOps sous une
        // autre identité que la sienne, sans que rien ne le signale — même classe de défaut que
        // l'alerte #7 (connexion stockée mais ignorée). Sa connexion est désormais conservée, et
        // l'échec se manifeste à l'appel, avec le code d'erreur d'Azure DevOps.
        const string json = """
            {"ado":{"orgUrl":"https://dev.azure.com/acme","project":"TMA","repo":"acme-custos","patSecretRef":"Missing:Pat"}}
            """;

        var ado = TenantAdoResolver.Resolve(json, Instance, Secrets());

        ado.Should().NotBeSameAs(Instance);
        ado.Repo.Should().Be("acme-custos", "on reste sur le dépôt du client");
        (await ado.GetPatAsync()).Should().BeNull("le secret est absent — l'appel échouera, il n'empruntera pas une autre identité");
    }
}
