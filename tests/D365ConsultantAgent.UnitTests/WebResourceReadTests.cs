using D365ConsultantAgent.Dataverse;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// Proposition #50b — relire une web resource publiée. Décodage du contenu.
///
/// <para>Constaté le 29/07 en jouant T4b, dont l'énoncé était « faire évoluer une web resource
/// existante » : aucun tool n'en lisait le contenu. La réécriture s'est faite <b>à l'aveugle</b>,
/// possible seulement parce que j'avais écrit ce script une heure plus tôt. En TMA réelle, un
/// upsert remplace tout : écrire sans lire détruit ce qui a été modifié hors D365ConsultantAgent.</para>
///
/// <para>La cause n'était pas une architecture manquante mais une colonne absente du
/// <c>ColumnSet</c> — d'où le soin porté ici à ce que le décodage ne <b>mente</b> jamais sur ce
/// qu'il a lu.</para>
/// </summary>
public class WebResourceReadTests
{
    private static string Encode(string javascript) =>
        Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(javascript));

    [Fact]
    public void An_accented_script_survives_the_round_trip()
    {
        // Le script livré en T4b porte « Catégorie », « prête », « refusée ». Un décodage en
        // latin-1 les mutilerait sans rien casser d'autre — donc sans que rien ne le signale.
        const string source = "// Catégorie obligatoire — le total TTC est affiché, la soumission refusée sinon.";

        ServiceClientDataverseGateway.DecodeContent(Encode(source)).Should().Be(source);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Nothing_read_yields_null_rather_than_an_empty_script(string? stored)
    {
        // « Pas de contenu » et « contenu vide » n'ont pas le meme sens pour l'appelant : le
        // premier invite a demander le contenu, le second ferait croire a un script vide.
        ServiceClientDataverseGateway.DecodeContent(stored).Should().BeNull();
    }

    [Fact]
    public void An_undecodable_payload_comes_back_as_it_is_rather_than_swallowed()
    {
        // Voir la valeur brute est ce qui permet de diagnostiquer ; rendre null dirait
        // « script vide » la ou la verite est « script illisible ».
        const string garbage = "ceci n'est pas du base64 !!";

        ServiceClientDataverseGateway.DecodeContent(garbage).Should().Be(garbage);
    }
}
