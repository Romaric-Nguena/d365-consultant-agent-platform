using System.Diagnostics;
using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// #69 — le dépôt de sources du client ne doit pas recevoir les sorties de compilation.
///
/// <para><b>Le défaut, mesuré le 03/08/2026</b> en me mettant à la place d'un consultant qui
/// récupère le code : le dépôt du client portait <b>130 fichiers de bin/ et obj/ sur 137 suivis</b>,
/// et <c>git clone</c> <b>échouait</b> sous Windows — les assemblies satellites localisées du moteur
/// de test dépassent la limite de longueur de chemin. Sept fichiers de code utiles, et un dépôt
/// qu'un consultant ne pouvait littéralement pas cloner.</para>
///
/// <para><b>La cause</b> : <c>commit_files</c> commite « . », c'est-à-dire tout le dépôt, et aucun
/// <c>.gitignore</c> n'était jamais écrit. Chaque commit qui suivait une compilation embarquait donc
/// ses artefacts.</para>
///
/// <para><b>Première correction, fausse — et attrapée par la suite de tests</b> : des exclusions de
/// chemin sur <c>git add</c>. Mesuré : <c>git add -A -- &lt;sous-chemin&gt; :(exclude)**/bin/**</c>
/// ne met <b>rien</b> en index, les motifs étant ancrés à la racine alors que le chemin positif
/// restreint la portée. Les snapshots de solution auraient cessé de commiter, en silence.</para>
///
/// <para>D'où ce test : sur un <b>vrai dépôt git</b>, avec le <c>.gitignore</c> réellement livré.</para>
/// </summary>
public class PluginRepoHygieneTests : IDisposable
{
    private readonly string _repo = Path.Combine(Path.GetTempPath(), "d365agent-hygiene", Guid.NewGuid().ToString("N"));

    public PluginRepoHygieneTests()
    {
        Directory.CreateDirectory(_repo);
        Git("init", "--initial-branch=main");
    }

    private string Git(params string[] args)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = _repo, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
        {
            info.ArgumentList.Add(a);
        }

        using var process = Process.Start(info)!;
        var sortie = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd();
        process.WaitForExit();
        process.ExitCode.Should().Be(0, "git {0} a échoué : {1}", string.Join(' ', args), sortie);
        return sortie;
    }

    private void Ecrire(string relatif, string contenu)
    {
        var chemin = Path.Combine(_repo, relatif.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(chemin)!);
        File.WriteAllText(chemin, contenu);
    }

    /// <summary>Le fichier réellement livré, pas une copie approximative écrite pour le test.</summary>
    private static string ModeleLivre()
    {
        var chemin = Path.Combine(AppContext.BaseDirectory, "templates", "plugin", "gitignore.template");
        File.Exists(chemin).Should().BeTrue(
            "le modèle doit accompagner le binaire : sans lui, la protection ne part jamais chez le client");
        return File.ReadAllText(chemin);
    }

    [Fact]
    public async Task Build_outputs_never_reach_the_client_repository()
    {
        Ecrire(".gitignore", ModeleLivre());
        Ecrire("src/Contoso.Plugins/Service.cs", "// du code");
        Ecrire("src/Contoso.Plugins/bin/Release/net462/Contoso.Plugins.dll", "binaire");
        Ecrire("src/Contoso.Plugins/obj/Release/net462/Contoso.Plugins.csproj.nuget.g.props", "<Project/>");
        Ecrire("tests/Contoso.Plugins.Tests/bin/Debug/net48/fr/Microsoft.TestPlatform.CoreUtilities.resources.dll", "binaire");

        // C'est bien « . » que commit_files utilise : tout le dépôt, d'où l'entrée des artefacts.
        var commit = await new GitCliSnapshotWriter().CommitAsync(_repo, ".", "code du ticket");

        commit.Changed.Should().BeTrue();
        var suivis = Git("ls-tree", "-r", "--name-only", "HEAD").Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => l.Trim()).ToList();

        suivis.Should().Contain("src/Contoso.Plugins/Service.cs");
        suivis.Should().Contain(".gitignore");
        suivis.Should().NotContain(f => f.Contains("/bin/"), "une sortie de compilation ne se versionne pas");
        suivis.Should().NotContain(f => f.Contains("/obj/"));
    }

    [Fact]
    public async Task The_strong_name_key_is_deliberately_kept()
    {
        // La clé N'EST PAS un artefact : Dataverse refuse une assembly non signée, et en regénérer
        // une changerait le jeton de clé publique — donc l'identité de l'assembly pour la
        // plateforme, qui la traiterait comme une autre. Un `.gitignore` trop large la perdrait.
        Ecrire(".gitignore", ModeleLivre());
        Ecrire("src/Contoso.Plugins/Contoso.Plugins.snk", "clé");

        await new GitCliSnapshotWriter().CommitAsync(_repo, ".", "projet");

        Git("ls-tree", "-r", "--name-only", "HEAD").Should().Contain("Contoso.Plugins.snk");
    }

    [Fact]
    public async Task A_repository_without_the_ignore_file_shows_what_used_to_happen()
    {
        // Le témoin : sans `.gitignore`, tout entre. Ce test dit ce que le correctif empêche, et
        // tomberait si quelqu'un croyait que git écarte ces dossiers de lui-même.
        Ecrire("src/Contoso.Plugins/Service.cs", "// du code");
        Ecrire("src/Contoso.Plugins/bin/Release/net462/Contoso.Plugins.dll", "binaire");

        await new GitCliSnapshotWriter().CommitAsync(_repo, ".", "sans protection");

        Git("ls-tree", "-r", "--name-only", "HEAD").Should().Contain("/bin/",
            "git n'ignore rien tout seul — c'est bien le fichier qui protège, pas la bonne volonté");
    }

    public void Dispose()
    {
        GC.SuppressFinalize(this);
        try
        {
            foreach (var f in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(f, FileAttributes.Normal);
            }

            Directory.Delete(_repo, recursive: true);
        }
        catch (IOException)
        {
        }
    }
}
