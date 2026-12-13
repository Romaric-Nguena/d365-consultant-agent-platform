using System.ComponentModel;
using System.Reflection;
using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// #141 — aucune description de tool ne doit annoncer l'ancien nom de branche.
///
/// <para>#133 avait centralisé le nom dans <see cref="TicketBranch"/> et corrigé tous les usages
/// réels. Trois <b>textes</b> disaient encore <c>plugins/&lt;WI&gt;</c>, dont la description de
/// <c>create_pull_request</c>. Le 25/08/2026, une session compétente en a tiré deux diagnostics
/// faux : elle a cherché une branche que le code nomme autrement, puis a conclu que la PR de code
/// ne concernait que le C# de plugin.</para>
///
/// <para><b>La description d'un tool est le contrat que le modèle lit.</b> Corriger le comportement
/// sans corriger ce que le produit dit de son comportement laisse le défaut entier. Ce test échoue
/// si l'ancien préfixe réapparaît quelque part dans la surface exposée à l'agent.</para>
/// </summary>
public class StaleToolDescriptionsTests
{
    private static IEnumerable<(string Owner, string Text)> Descriptions()
    {
        var assembly = typeof(D365ConsultantAgent.Mcp.Tools.DeliveryTools).Assembly;
        foreach (var type in assembly.GetTypes().Where(t => t.Namespace == "D365ConsultantAgent.Mcp.Tools"))
        {
            foreach (var method in type.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            {
                var onMethod = method.GetCustomAttribute<DescriptionAttribute>();
                if (onMethod is not null)
                {
                    yield return ($"{type.Name}.{method.Name}", onMethod.Description);
                }

                foreach (var parameter in method.GetParameters())
                {
                    var onParameter = parameter.GetCustomAttribute<DescriptionAttribute>();
                    if (onParameter is not null)
                    {
                        yield return ($"{type.Name}.{method.Name}({parameter.Name})", onParameter.Description);
                    }
                }
            }
        }
    }

    /// <summary>
    /// La forme d'un NOM DE BRANCHE : <c>plugins/</c> suivi d'un espace réservé ou d'un numéro.
    /// Le préfixe négatif écarte les chemins de projet légitimes — <c>src/Acme.Plugins/…</c> a fait
    /// échouer la première version de ce test, à juste titre pour un motif trop large.
    /// </summary>
    private static readonly System.Text.RegularExpressions.Regex AncienneBranche =
        new(@"(?<![\w.])plugins/(<|\{|\d)", System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    [Fact]
    public void Aucune_description_n_annonce_l_ancien_prefixe_de_branche()
    {
        var coupables = Descriptions()
            .Where(d => AncienneBranche.IsMatch(d.Text))
            .Select(d => d.Owner)
            .ToList();

        coupables.Should().BeEmpty(
            "les tools doivent annoncer '{0}/<WI>' — #133 a renommé le code, #141 les textes",
            TicketBranch.Prefix);
    }

    [Fact]
    public void Le_prefixe_reel_est_bien_celui_qu_on_annonce()
    {
        // Garde-fou dans l'autre sens : si quelqu'un rebascule la constante, le test ci-dessus
        // deviendrait vert pour une mauvaise raison.
        TicketBranch.Prefix.Should().Be("code");
        TicketBranch.For("205").Should().Be("code/205");
    }

    [Fact]
    public void La_pr_de_code_n_est_plus_annoncee_comme_reservee_au_C_sharp()
    {
        // #142 — c'est cette formulation qui a fait conclure, a tort, qu'un ticket livrant du
        // JavaScript sortait du perimetre de la revue de code. La PR depend du journal du run,
        // jamais du langage.
        var creation = Descriptions().Single(d => d.Owner == "DeliveryTools.CreatePullRequestAsync");

        creation.Text.Should().NotContain("carrying the plugin C#");
        creation.Text.Should().Contain("codeError");
    }
}
