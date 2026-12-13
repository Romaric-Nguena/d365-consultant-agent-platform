using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// #67 — <c>run_unit_tests</c> doit dire combien de tests ont tourné.
///
/// <para><b>Le défaut.</b> Constaté le 03/08/2026 en jouant T5 : le tool rendait « succeeded » et
/// une queue de log entièrement remplie d'avertissements MSBuild. Impossible d'y lire le décompte —
/// il a fallu relancer la commande à la main pour apprendre qu'il y avait six tests.</para>
///
/// <para><b>Et le vrai danger derrière.</b> Un projet de test <b>vide</b> sort aussi en code 0. Un
/// ticket pouvait donc afficher « tests verts » sans qu'aucun test n'existe — la même forme de faux
/// vert que #64, #65, #66 et #68 : pas une erreur, une réponse plausible et fausse.</para>
///
/// <para>Les sorties ci-dessous sont celles réellement observées, pas des sorties inventées.</para>
/// </summary>
public class DotnetTestSummaryTests
{
    private const string SixVerts =
        "Passed!  - Failed:     0, Passed:     6, Skipped:     0, Total:     6, Duration: 823 ms"
        + " - Contoso.ExpensePlugins.Tests.dll (net48)";

    [Fact]
    public void The_count_is_read_from_the_summary_line()
    {
        DotnetTestSummary.Parse(SixVerts).Should().Be(new PluginTestCounts(6, 6, 0, 0));
    }

    [Fact]
    public void A_failure_is_counted_as_such()
    {
        const string sortie =
            "Failed!  - Failed:     1, Passed:     5, Skipped:     0, Total:     6, Duration: 14 s - X.dll (net8.0)";

        DotnetTestSummary.Parse(sortie).Should().Be(new PluginTestCounts(6, 5, 1, 0));
    }

    [Fact]
    public void Several_test_projects_are_summed()
    {
        // Sans addition, une solution à plusieurs projets ne rapporterait que le dernier.
        const string sortie = """
            Passed!  - Failed:     0, Passed:   359, Skipped:     0, Total:   359, Duration: 3 s - Unit.dll (net8.0)
            Passed!  - Failed:     0, Passed:   226, Skipped:     0, Total:   226, Duration: 56 s - Integration.dll (net8.0)
            """;

        DotnetTestSummary.Parse(sortie).Should().Be(new PluginTestCounts(585, 585, 0, 0));
    }

    [Fact]
    public void An_empty_test_project_reports_zero_and_not_unknown()
    {
        // Le cœur du défaut : ce cas sort en code 0. Le distinguer d'un décompte illisible est ce
        // qui permet de le refuser sans refuser les autres.
        const string sortie = "No test is available in C:\\repo\\tests\\Vide\\bin\\Release\\net48\\Vide.dll.";

        DotnetTestSummary.Parse(sortie).Should().Be(new PluginTestCounts(0, 0, 0, 0));
    }

    [Fact]
    public void An_unreadable_output_is_null_and_never_zero()
    {
        // Null n'est pas zéro. Ne pas savoir combien de tests ont tourné n'autorise pas à conclure
        // qu'il n'y en avait aucun : fabriquer un échec depuis sa propre incapacité à lire serait le
        // défaut symétrique de celui qu'on ferme.
        DotnetTestSummary.Parse("warning MSB3277: références unifiées…").Should().BeNull();
        DotnetTestSummary.Parse("").Should().BeNull();
        DotnetTestSummary.Parse(null).Should().BeNull();
    }

    [Fact]
    public void The_summary_survives_a_flood_of_build_warnings()
    {
        // La situation réelle du 03/08 : la queue du log ne montrait que des avertissements. La
        // synthèse existe pourtant, plus haut — c'est bien la lecture qui manquait, pas la donnée.
        var bruit = string.Join("\n", Enumerable.Range(0, 200).Select(i =>
            $"C:\\dotnet\\sdk\\Microsoft.Common.CurrentVersion.targets(2433,5): warning MSB3277: unification {i}"));

        DotnetTestSummary.Parse(SixVerts + "\n" + bruit).Should().Be(new PluginTestCounts(6, 6, 0, 0));
    }
}
