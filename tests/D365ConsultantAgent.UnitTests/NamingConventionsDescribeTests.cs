using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// Proposition #46 — l'agent doit pouvoir <b>lire</b> les conventions avant de planifier.
///
/// <para>Constaté le 29/07/2026 en jouant le ticket T2 : <c>create_column</c> a refusé
/// <c>demo_vatrate</c> parce qu'un décimal doit finir par <c>dec</c>. Le refus est arrivé
/// <b>après</b> l'approbation du plan — il l'a donc invalidé, et a fait revenir l'humain une
/// seconde fois pour une règle que le produit connaissait depuis le début.</para>
///
/// <para>La propriété qui compte n'est pas « une description existe », c'est que la description
/// et la validation <b>ne puissent pas diverger</b> : elles lisent la même table de règles. Ces
/// tests le vérifient en confrontant les deux.</para>
/// </summary>
public class NamingConventionsDescribeTests
{
    [Fact]
    public void Every_described_rule_accepts_a_name_built_from_its_own_description()
    {
        // Le test qui a de la valeur : pour chaque type, on fabrique un nom conforme a ce que la
        // description annonce, et on verifie que la VALIDATION l'accepte. Si les deux se
        // desynchronisaient, ce test tomberait.
        var conventions = NamingConventions.ProductDefault;
        var decrites = conventions.Describe("demo");

        decrites.Should().NotBeEmpty();

        foreach (var (typeKey, attendu) in decrites)
        {
            // « demo_<name>dec » → « demo_vatratedec » : on remplace le motif par un nom concret.
            var nom = attendu.Replace("<prefix>", "demo").Replace("<name>", "vatrate");
            if (nom.Contains(' '))
            {
                // Les descriptions en prose (texte, multiligne) portent une contrainte negative :
                // on se contente d'un nom sans suffixe reserve.
                nom = "demo_label";
            }

            var acte = () => conventions.Validate(typeKey, nom, "demo");

            acte.Should().NotThrow($"la description du type '{typeKey}' annonce « {attendu} », " +
                                   $"donc « {nom} » doit etre accepte");
        }
    }

    [Fact]
    public void The_description_uses_the_prefix_it_is_given()
    {
        NamingConventions.ProductDefault.Describe("fft")["decimal"]
            .Should().Contain("fft").And.NotContain("<prefix>");
    }

    [Fact]
    public void The_case_that_broke_in_production_is_now_readable_up_front()
    {
        // Exactement la regle qui a coute un plan approuve.
        NamingConventions.ProductDefault.Describe("demo")["decimal"]
            .Should().Be("demo_<name>dec");
    }

    [Fact]
    public void A_client_override_is_reflected_in_what_is_described()
    {
        // Si un client surcharge une regle, c'est SA regle que l'agent doit lire — sinon la
        // lecture mentirait sur ce qui sera applique.
        var conventions = NamingConventions.FromLayers(
            null,
            """{"columnPatterns":{"integer":"^[a-z0-9]*nombre$"}}""");

        conventions.Describe("demo")["integer"].Should().Contain("^[a-z0-9]*nombre$");

        var acte = () => conventions.Validate("integer", "demo_lignenombre", "demo");
        acte.Should().NotThrow("la regle decrite est bien celle qui est appliquee");
    }
}
