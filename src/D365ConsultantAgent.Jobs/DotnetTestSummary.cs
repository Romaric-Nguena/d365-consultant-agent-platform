using System.Globalization;
using System.Text.RegularExpressions;
using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.Jobs;

/// <summary>
/// Lit le décompte de <c>dotnet test</c> dans sa sortie.
///
/// <para><b>Le défaut que ceci ferme (#67).</b> Constaté le 03/08/2026 en jouant T5 :
/// <c>run_unit_tests</c> rendait « succeeded » et une queue de log entièrement remplie
/// d'avertissements MSBuild. Impossible d'y lire combien de tests avaient tourné — il a fallu
/// relancer la commande à la main pour apprendre qu'il y en avait six.</para>
///
/// <para><b>Et surtout</b> : un projet de test <b>vide</b> sort aussi en code 0. Un ticket pouvait
/// donc afficher « tests verts » sans qu'aucun test n'existe. C'est la même forme de faux vert que
/// #64, #65, #66 et #68 — pas une erreur, une réponse plausible et fausse.</para>
///
/// <para><b>Pourquoi une fonction pure.</b> Elle se teste sans lancer quoi que ce soit, sur les
/// sorties réellement observées. Et la langue est forcée à l'anglais côté appelant : analyser une
/// sortie traduite reviendrait à faire dépendre le verdict de la locale du poste.</para>
/// </summary>
internal static class DotnetTestSummary
{
    /// <summary>
    /// La ligne de synthèse, une par assembly de test :
    /// <c>Passed! - Failed: 0, Passed: 6, Skipped: 0, Total: 6, Duration: 823 ms - X.dll (net48)</c>
    /// </summary>
    private static readonly Regex Ligne = new(
        @"Failed:\s*(?<failed>\d+),\s*Passed:\s*(?<passed>\d+),\s*Skipped:\s*(?<skipped>\d+),\s*Total:\s*(?<total>\d+)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Ce que dit le moteur quand l'assembly ne contient aucun test.</summary>
    private static readonly Regex AucunTest = new(
        @"No test (is|matches|source) (available|the given)", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>
    /// Rend le décompte, ou <b>null</b> si la sortie ne permet pas de le lire.
    ///
    /// <para>Null n'est pas zéro, et la distinction est le cœur du correctif : ne pas savoir
    /// combien de tests ont tourné n'autorise pas à conclure qu'il n'y en avait aucun. Fabriquer un
    /// échec depuis sa propre incapacité à lire serait le défaut symétrique de celui qu'on ferme.</para>
    /// </summary>
    public static PluginTestCounts? Parse(string? output)
    {
        if (string.IsNullOrWhiteSpace(output))
        {
            return null;
        }

        var lignes = Ligne.Matches(output);
        if (lignes.Count == 0)
        {
            // Aucune synthèse, mais un message explicite : le projet ne contient pas de test.
            // C'est un décompte à zéro, connu et non deviné.
            return AucunTest.IsMatch(output) ? new PluginTestCounts(0, 0, 0, 0) : null;
        }

        var total = 0;
        var passed = 0;
        var failed = 0;
        var skipped = 0;

        // Une ligne par assembly : on additionne, sinon une solution à plusieurs projets de test
        // ne rapporterait que le dernier.
        foreach (Match ligne in lignes)
        {
            total += Nombre(ligne, "total");
            passed += Nombre(ligne, "passed");
            failed += Nombre(ligne, "failed");
            skipped += Nombre(ligne, "skipped");
        }

        return new PluginTestCounts(total, passed, failed, skipped);
    }

    private static int Nombre(Match ligne, string groupe) =>
        int.Parse(ligne.Groups[groupe].Value, CultureInfo.InvariantCulture);
}
