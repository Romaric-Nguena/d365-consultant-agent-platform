using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// #158 — le nom unique d'une commande moderne doit porter l'application.
///
/// <para>Jusqu'au 25/08/2026 nous écrivions trois segments. Le bouton fonctionnait, partait dans la
/// solution, s'exportait — et <b>aucune interface Microsoft ne savait le modifier</b>. La mesure a
/// tranché : un bouton créé par le concepteur sur la même table, avec le même
/// <c>contextvalue</c> et le même emplacement, porte cinq segments dont le nom unique de
/// l'application. C'est le seul écart structurel entre les deux.</para>
///
/// <para>Les deux échantillons réels, relevés sur <c>contoso_expensereport</c> :</para>
/// <code>
/// contoso__SubmitTest!234939f1a2544075aec90e0a53184a7d!contoso_ExpenseTrackerTEST!contoso_expensereport!0
/// ffm_Submit!contoso_expensereport!0
/// </code>
/// </summary>
public class ModernCommandNameTests
{
    private static readonly Guid App = Guid.Parse("234939f1-a254-4075-aec9-0e0a53184a7d");

    [Fact]
    public void Le_nom_porte_les_cinq_segments_du_concepteur()
    {
        var nom = ModernCommandName.For("ffm", App, "contoso_ExpenseTrackerTEST", "contoso_expensereport", "Submit", 0);

        nom.Should().Be("ffm_Submit!234939f1a2544075aec90e0a53184a7d!contoso_ExpenseTrackerTEST!contoso_expensereport!0");
        nom.Split('!').Should().HaveCount(5);
    }

    [Fact]
    public void L_identifiant_d_application_s_ecrit_sans_tirets()
    {
        // C'est la forme observee chez le concepteur : 32 caracteres, aucun tiret. Hypothese sur
        // ce QU'IL encode, certitude sur sa forme.
        ModernCommandName.For("ffm", App, "app", "t", "L", 0)
            .Split('!')[1].Should().Be("234939f1a2544075aec90e0a53184a7d").And.HaveLength(32);
    }

    [Theory]
    [InlineData("Submit", "ffm_Submit")]
    [InlineData("Submit Test", "ffm_SubmitTest")]
    [InlineData("Valider !", "ffm_Valider")]
    public void Le_libelle_est_reduit_aux_lettres_et_chiffres(string label, string attendu)
    {
        ModernCommandName.For("ffm", App, "app", "t", label, 0).Split('!')[0].Should().Be(attendu);
    }

    [Fact]
    public void Les_lettres_accentuees_traversent_le_slug()
    {
        // Comportement HERITE, verifie ici pour qu'il soit vu plutot que subi : `char.IsLetterOrDigit`
        // accepte « é », donc un libelle accentue produit un nom unique accentue. Ca n'a jamais ete
        // decide — c'etait deja le cas avant #158 — et personne n'a verifie ce que la plateforme en
        // fait. A trancher separement : un identifiant immuable merite mieux qu'un effet de bord.
        ModernCommandName.For("ffm", App, "app", "t", "Vérifier l'écart", 0)
            .Split('!')[0].Should().Be("ffm_Vérifierlécart");
    }

    [Fact]
    public void Un_libelle_sans_lettre_ni_chiffre_est_refuse()
    {
        // Mieux vaut refuser que produire `ffm_!...`, un identifiant immuable et absurde.
        var acte = () => ModernCommandName.For("ffm", App, "app", "t", "!!! ???", 0);

        acte.Should().Throw<ArgumentException>().WithMessage("*no letter or digit*");
    }

    [Fact]
    public void L_ancien_nom_a_trois_segments_reste_calculable()
    {
        // On lit encore l'existant : les boutons ecrits avant #158 ne sont pas renommes — un nom
        // unique est immuable, et renommer en silence dans l'environnement d'un client serait pire
        // que l'incoherence.
        ModernCommandName.Legacy("ffm", "contoso_expensereport", "Submit", 0)
            .Should().Be("ffm_Submit!contoso_expensereport!0");
    }

    [Fact]
    public void L_application_se_relit_dans_un_nom_a_cinq_segments()
    {
        ModernCommandName.AppOf(
            "contoso__SubmitTest!234939f1a2544075aec90e0a53184a7d!contoso_ExpenseTrackerTEST!contoso_expensereport!0")
            .Should().Be("contoso_ExpenseTrackerTEST");
    }

    [Theory]
    [InlineData("ffm_Submit!contoso_expensereport!0")]
    [InlineData("")]
    [InlineData("n_importe_quoi")]
    public void Un_nom_sans_segment_applicatif_n_en_rend_aucun(string nom)
    {
        ModernCommandName.AppOf(nom).Should().BeNull();
    }

    [Fact]
    public void Le_nom_du_concepteur_est_reconnu_comme_editable()
    {
        // L'echantillon reel, tel quel — y compris son double tiret bas, que nous n'expliquons pas
        // et que nous n'imitons donc pas : la lecture doit malgre tout le reconnaitre.
        ModernCommandName.IsDesignerVisible(
            "contoso__SubmitTest!234939f1a2544075aec90e0a53184a7d!contoso_ExpenseTrackerTEST!contoso_expensereport!0")
            .Should().BeTrue();
    }

    [Fact]
    public void Le_nom_que_nous_ecrivions_avant_ne_l_est_pas()
    {
        ModernCommandName.IsDesignerVisible("ffm_Submit!contoso_expensereport!0").Should().BeFalse();
    }

    [Fact]
    public void Ce_que_nous_ecrivons_maintenant_l_est()
    {
        var nom = ModernCommandName.For("ffm", App, "contoso_ExpenseTrackerTEST", "contoso_expensereport", "Submit", 0);

        ModernCommandName.IsDesignerVisible(nom).Should().BeTrue();
    }
}
