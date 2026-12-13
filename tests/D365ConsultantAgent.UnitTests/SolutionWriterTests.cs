using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// #91 — la solution du dépôt client. Sans elle, Visual Studio ouvre des <b>dossiers</b> : pas
/// d'Explorateur de tests, pas de F5. C'est le premier écran que voit un consultant.
/// </summary>
public class SolutionWriterTests : IDisposable
{
    private readonly string _repo = Path.Combine(Path.GetTempPath(), "d365agent-slnx", Guid.NewGuid().ToString("N"));

    public SolutionWriterTests() => Directory.CreateDirectory(_repo);

    private void Poser(string relatif)
    {
        var chemin = Path.Combine(_repo, relatif.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(chemin)!);
        File.WriteAllText(chemin, "<Project />");
    }

    private string Lire() => File.ReadAllText(Path.Combine(_repo, "Acme.Plugins.slnx"));

    [Fact]
    public void La_solution_reference_le_projet_plugin()
    {
        var ecrit = SolutionWriter.EnsureSolution(_repo, "Acme.Plugins", "src/Acme.Plugins");

        ecrit.Should().Be("Acme.Plugins.slnx");
        Lire().Should().Contain("src/Acme.Plugins/Acme.Plugins.csproj");
    }

    [Fact]
    public void Le_projet_de_tests_y_entre_des_qu_il_existe()
    {
        // C'est lui qui donne l'Explorateur de tests — l'oublier vide la solution de son intérêt.
        Poser("tests/Acme.Plugins.Tests/Acme.Plugins.Tests.csproj");

        SolutionWriter.EnsureSolution(_repo, "Acme.Plugins", "src/Acme.Plugins");

        Lire().Should().Contain("tests/Acme.Plugins.Tests/Acme.Plugins.Tests.csproj");
    }

    [Fact]
    public void Un_projet_de_tests_apparu_APRES_coup_est_ajoute_a_la_solution_existante()
    {
        // Le cas réel : le scaffold ne crée pas de projet de tests, il arrive au ticket suivant.
        // Sans ce rattrapage, la solution resterait à jamais sans ses tests.
        SolutionWriter.EnsureSolution(_repo, "Acme.Plugins", "src/Acme.Plugins");
        Poser("tests/Acme.Plugins.Tests/Acme.Plugins.Tests.csproj");

        var ecrit = SolutionWriter.EnsureSolution(_repo, "Acme.Plugins", "src/Acme.Plugins");

        ecrit.Should().Be("Acme.Plugins.slnx");
        Lire().Should().Contain("tests/Acme.Plugins.Tests/Acme.Plugins.Tests.csproj")
            .And.Contain("src/Acme.Plugins/Acme.Plugins.csproj", "et l'existant n'est pas perdu");
    }

    [Fact]
    public void Rejouer_ne_duplique_rien_et_ne_reecrit_pas()
    {
        Poser("tests/Acme.Plugins.Tests/Acme.Plugins.Tests.csproj");
        SolutionWriter.EnsureSolution(_repo, "Acme.Plugins", "src/Acme.Plugins");
        var avant = Lire();

        SolutionWriter.EnsureSolution(_repo, "Acme.Plugins", "src/Acme.Plugins").Should().BeNull();
        Lire().Should().Be(avant);
    }

    [Fact]
    public void Ce_que_le_client_a_ajoute_lui_meme_survit()
    {
        // Passé sa création, la solution appartient au client. On n'y ajoute qu'un manque, jamais
        // en réécrivant : un projet maison effacé serait une perte de travail, pas une correction.
        SolutionWriter.EnsureSolution(_repo, "Acme.Plugins", "src/Acme.Plugins");
        var chemin = Path.Combine(_repo, "Acme.Plugins.slnx");
        File.WriteAllText(chemin, File.ReadAllText(chemin)
            .Replace("</Solution>", "  <Folder Name=\"/outils/\">\n    <Project Path=\"outils/Maison.csproj\" />\n  </Folder>\n</Solution>"));
        Poser("tests/Acme.Plugins.Tests/Acme.Plugins.Tests.csproj");

        SolutionWriter.EnsureSolution(_repo, "Acme.Plugins", "src/Acme.Plugins");

        Lire().Should().Contain("outils/Maison.csproj", "le projet du client n'est jamais perdu")
            .And.Contain("tests/Acme.Plugins.Tests/Acme.Plugins.Tests.csproj");
    }

    [Fact]
    public void Le_format_est_bien_du_XML_slnx_et_non_l_ancien_sln()
    {
        SolutionWriter.EnsureSolution(_repo, "Acme.Plugins", "src/Acme.Plugins");

        Lire().Should().StartWith("<Solution>")
            .And.NotContain("Microsoft Visual Studio Solution File",
                "l'ancien format obligeait à fabriquer des GUID de projet, mal");
        File.Exists(Path.Combine(_repo, "Acme.Plugins.sln")).Should().BeFalse();
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_repo, recursive: true);
        }
        catch (IOException)
        {
            // Un dossier temporaire laissé derrière ne justifie pas de faire échouer une suite verte.
        }
    }
}
