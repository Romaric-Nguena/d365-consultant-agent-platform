using System.Xml.Linq;

namespace D365ConsultantAgent.Jobs;

/// <summary>
/// La solution du dépôt client, au format <c>.slnx</c> (#91).
///
/// <para><b>Pourquoi elle existe.</b> Sans solution, un consultant qui clone le dépôt de son client
/// ouvre des <b>dossiers</b> dans Visual Studio : pas d'Explorateur de tests, pas de F5, gestion
/// NuGet dégradée. C'est le premier écran qu'il voit de l'outil, et il donnait l'impression d'un
/// projet inachevé.</para>
///
/// <para><b>Pourquoi <c>.slnx</c> et non <c>.sln</c>.</b> C'est le format produit par défaut par le
/// SDK .NET et lu nativement par Visual Studio 2022 17.14+ / 2026. Il tient en quelques lignes de
/// XML au lieu d'une vingtaine de GUID, donc il se relit en revue — et il n'oblige pas à fabriquer
/// des identifiants de projet, ce qu'un gabarit statique faisait mal : deux projets y auraient
/// hérité du même GUID.</para>
///
/// <para><b>Ce qu'on ne fait pas.</b> On ne réécrit jamais une solution existante : passé sa
/// création, elle appartient au client, qui y range ses propres projets. La seule exception est
/// l'<b>ajout</b> d'un projet de tests qui existe sur le disque sans y être référencé — un oubli
/// coûteux (pas d'Explorateur de tests) et sans risque à corriger, puisqu'on n'enlève rien.</para>
/// </summary>
public static class SolutionWriter
{
    /// <summary>
    /// Crée la solution si elle manque, ou y ajoute le projet de tests s'il existe sans y figurer.
    /// Rend le chemin relatif écrit, ou <c>null</c> quand il n'y avait rien à faire.
    /// </summary>
    public static string? EnsureSolution(string repo, string assemblyName, string projectDirectory)
    {
        var nom = $"{assemblyName}.slnx";
        var chemin = Path.Combine(repo, nom);

        var projet = Normalise(Path.Combine(projectDirectory, $"{assemblyName}.csproj"));
        var tests = Normalise(Path.Combine("tests", $"{assemblyName}.Tests", $"{assemblyName}.Tests.csproj"));
        var testsExistent = File.Exists(Path.Combine(repo, tests.Replace('/', Path.DirectorySeparatorChar)));

        if (!File.Exists(chemin))
        {
            var solution = new XElement("Solution", Dossier("/src/", projet));
            if (testsExistent)
            {
                solution.Add(Dossier("/tests/", tests));
            }

            File.WriteAllText(chemin, new XDocument(solution).ToString() + Environment.NewLine);
            return nom;
        }

        // Elle existe : on n'y touche que pour un manque, et seulement celui-là.
        if (!testsExistent)
        {
            return null;
        }

        var document = XDocument.Load(chemin);
        var deja = document.Descendants("Project")
            .Any(p => string.Equals(Normalise(p.Attribute("Path")?.Value ?? string.Empty), tests, StringComparison.OrdinalIgnoreCase));
        if (deja)
        {
            return null;
        }

        document.Root!.Add(Dossier("/tests/", tests));
        document.Save(chemin);
        return nom;
    }

    private static XElement Dossier(string nom, string projet) =>
        new("Folder", new XAttribute("Name", nom), new XElement("Project", new XAttribute("Path", projet)));

    /// <summary>Le format attend des séparateurs POSIX, quel que soit l'OS qui a écrit le fichier.</summary>
    private static string Normalise(string chemin) => chemin.Replace('\\', '/');
}
