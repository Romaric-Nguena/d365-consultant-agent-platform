using D365ConsultantAgent.Mcp.Tools;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// #117 — la cle de verrou est une chaine LIBRE : le plan de controle ne resout rien dans Dataverse,
/// deux runs se coordonnent en posant la meme cle. Le champ s'appelait `ComponentId`, ce qui faisait
/// croire qu'un GUID etait exige — c'est ce qui a fait echouer l'appel pendant la campagne du 18/08.
/// </summary>
public class LockComponentInputTests
{
    [Fact]
    public void Le_NOM_est_la_cle_quand_il_est_donne()
    {
        new LockComponentInput("table", Name: "contoso_expense").Key.Should().Be("contoso_expense");
    }

    [Fact]
    public void L_identifiant_reste_accepte_pour_ne_rien_casser()
    {
        var id = Guid.NewGuid().ToString();

        new LockComponentInput("table", ComponentId: id).Key.Should().Be(id);
    }

    [Fact]
    public void Le_nom_l_emporte_quand_les_deux_sont_donnes()
    {
        // Verrouiller sous deux cles differentes selon l'humeur de l'appelant ferait que deux runs
        // croiraient se coordonner sans se voir.
        new LockComponentInput("table", Name: "contoso_expense", ComponentId: Guid.NewGuid().ToString())
            .Key.Should().Be("contoso_expense");
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("   ", null)]
    public void Sans_nom_ni_identifiant_la_cle_est_VIDE_et_le_service_refusera(string? nom, string? id)
    {
        // On ne fabrique pas de cle de substitution : une cle inventee verrouillerait quelque chose
        // que personne d'autre ne verrouillera jamais.
        new LockComponentInput("table", nom, id).Key.Should().BeEmpty();
    }
}
