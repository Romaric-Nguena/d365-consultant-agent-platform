using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// #75 — <c>commit_files</c> sait supprimer, pour qu'un refactor passe par l'outil.
///
/// <para><b>Le manque.</b> Constaté le 04/08/2026 au premier geste de T5c : le réalignement retirait
/// deux fichiers, et le tool ne savait qu'écrire. Il a fallu sortir du chemin outillé — donc hors
/// journal, hors gate, hors tout ce que la gouvernance apporte. Or renommer ou déplacer un fichier
/// est un geste banal : sans lui, <b>tout ticket de refactor</b> échappait à l'outil.</para>
///
/// <para>Ces tests portent surtout sur les <b>refus</b>. Savoir supprimer est facile ; savoir ce
/// qu'on refuse de supprimer est ce qui distingue un outil de refactor d'un outil dangereux.</para>
/// </summary>
public class CommitFileDeletionTests : IDisposable
{
    private readonly string _repo = Path.Combine(Path.GetTempPath(), "d365agent-suppr", Guid.NewGuid().ToString("N"));
    private readonly Run _run = new() { WorkItemId = "999" };

    private sealed class FakeRuns(Run run) : IRunLifecycleService
    {
        public Task<Run?> GetAsync(Guid runId, CancellationToken ct = default) => Task.FromResult<Run?>(run);

        public Task<Run> StartRunAsync(string w, RunType t = RunType.Bug, string? s = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Run> TransitionAsync(Guid r, RunState t, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class NoopJournal : IActionLogStore
    {
        public List<ActionLogEntry> Entrees { get; } = [];

        public Task<ActionLogEntry> AppendAsync(ActionLogEntry e, CancellationToken ct = default)
        {
            Entrees.Add(e);
            return Task.FromResult(e);
        }

        public Task<IReadOnlyList<ActionLogEntry>> GetByRunAsync(Guid r, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ActionLogEntry>>(Entrees);

        public Task<string?> LastWriteToolSinceAsync(DateTime d, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);
    }

    private sealed class NoopUsage : IUsageRecorder
    {
        public Task RecordAsync(UsageKind k, decimal q, string u, Guid? r = null, string? w = null, string? m = null, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class LocalWorkspace(string path) : IPluginWorkspace
    {
        public Task<string> GetWorkingCopyAsync(CancellationToken ct = default) => Task.FromResult(path);
    }

    public CommitFileDeletionTests()
    {
        Directory.CreateDirectory(_repo);
        Git("init", "--initial-branch=main");
        File.WriteAllText(Path.Combine(_repo, "README.md"), "socle");
        Git("add", "-A");
        Git("-c", "user.name=T", "-c", "user.email=t@t.local", "commit", "-m", "socle");
    }

    private string Git(params string[] args)
    {
        var info = new System.Diagnostics.ProcessStartInfo("git")
        {
            WorkingDirectory = _repo, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var a in args)
        {
            info.ArgumentList.Add(a);
        }

        using var p = System.Diagnostics.Process.Start(info)!;
        var sortie = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        return sortie;
    }

    private readonly NoopJournal _journal = new();

    private PluginPipeline Pipeline() => new(
        new FakeRuns(_run), new GitCliSnapshotWriter(), new NoArtifacts(), _journal, new NoopUsage(),
        new PluginPipelineOptions(), new LocalWorkspace(_repo));

    private sealed class NoArtifacts : IArtifactStore
    {
        public Task<string> SaveAsync(ArtifactLocation l, Stream c, string t = "application/octet-stream", CancellationToken ct = default) =>
            Task.FromResult("x");

        public Task<Stream> OpenReadAsync(string r, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<bool> ExistsAsync(string r, CancellationToken ct = default) => Task.FromResult(false);
    }

    private void Poser(string relatif, string contenu = "x")
    {
        var chemin = Path.Combine(_repo, relatif.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(chemin)!);
        File.WriteAllText(chemin, contenu);
    }

    [Fact]
    public async Task Le_travail_en_cours_du_consultant_n_est_PAS_emporte_par_le_commit_de_l_agent()
    {
        // #90. Depuis que la copie de travail peut être celle que le consultant a ouverte dans son
        // IDE, `git add .` ferait partir ses modifications à moitié finies dans la pull request de
        // l'agent. Un développeur à qui ça arrive une fois cesse, à juste titre, d'utiliser l'outil.
        Poser("src/EnCours.cs", "// je suis en train d'ecrire ceci");

        var resultat = await Pipeline().CommitFilesAsync(
            Guid.NewGuid(),
            [new PluginFile("src/Agent.cs", "// ecrit par l'agent")],
            "ajout de l'agent");

        var suivis = Git("show", "--name-only", "--pretty=format:", "HEAD");
        suivis.Should().Contain("src/Agent.cs");
        suivis.Should().NotContain("EnCours.cs", "ce fichier appartient au consultant, pas au ticket");

        resultat.LeftAside.Should().NotBeNull()
            .And.Subject.Should().Contain(p => p.Contains("EnCours.cs"),
                "et il faut le DIRE : sinon le consultant ne sait pas si son travail a ete pris, ignore ou perdu");
    }

    [Fact]
    public async Task A_rename_is_one_commit_that_writes_the_target_and_drops_the_source()
    {
        // Le geste meme d'un refactor, et la raison d'etre de ce correctif.
        Poser("src/Ancien.cs", "// ancienne classe");
        Git("add", "-A");
        Git("-c", "user.name=T", "-c", "user.email=t@t.local", "commit", "-m", "avant");

        var resultat = await Pipeline().CommitFilesAsync(
            _run.Id,
            [new PluginFile("src/Nouveau.cs", "// classe renommee")],
            "renommage",
            ["src/Ancien.cs"]);

        resultat.FilesWritten.Should().Contain("src/Nouveau.cs");
        resultat.FilesDeleted.Should().Contain("src/Ancien.cs");
        File.Exists(Path.Combine(_repo, "src", "Ancien.cs")).Should().BeFalse();
        Git("ls-tree", "-r", "--name-only", "HEAD").Should().Contain("Nouveau.cs").And.NotContain("Ancien.cs");
    }

    [Fact]
    public async Task Deleting_something_already_gone_is_not_a_failure()
    {
        // Rejeu d'un ticket de refactor : echouer sur « ce fichier n'existe plus » transformerait
        // un rejeu inoffensif en panne.
        var resultat = await Pipeline().CommitFilesAsync(
            _run.Id, [new PluginFile("src/A.cs", "// x")], "rejeu", ["src/DejaParti.cs"]);

        resultat.FilesDeleted.Should().BeEmpty("rien n'a ete supprime, et c'est normal");
    }

    [Fact]
    public async Task Nothing_under_dot_git_can_be_deleted()
    {
        // Effacer un fichier de .git ne casse pas un projet : ça casse son HISTORIQUE, et c'est
        // irrattrapable depuis le poste. La garde ne coute rien et evite l'irreparable.
        var act = () => Pipeline().CommitFilesAsync(
            _run.Id, [], "tentative", [".git/config"]);

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain(".git");
        File.Exists(Path.Combine(_repo, ".git", "config")).Should().BeTrue();
    }

    [Fact]
    public async Task A_path_escaping_the_repository_is_refused()
    {
        var act = () => Pipeline().CommitFilesAsync(_run.Id, [], "tentative", ["../../evil.cs"]);

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("escapes");
    }

    [Fact]
    public async Task A_directory_is_never_deleted_wholesale()
    {
        Poser("src/dossier/A.cs");

        var act = () => Pipeline().CommitFilesAsync(_run.Id, [], "tentative", ["src/dossier"]);

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("dossier");
        File.Exists(Path.Combine(_repo, "src", "dossier", "A.cs")).Should().BeTrue();
    }

    [Fact]
    public async Task Writing_and_deleting_the_same_path_is_a_contradiction()
    {
        // Quel que soit l'ordre choisi, l'appelant obtiendrait le contraire de la moitie de sa
        // demande sans le savoir. On refuse plutot que de trancher a sa place.
        var act = () => Pipeline().CommitFilesAsync(
            _run.Id, [new PluginFile("src/A.cs", "// x")], "contradiction", ["src/A.cs"]);

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("src/A.cs");
    }

    [Fact]
    public async Task A_commit_that_only_deletes_is_allowed()
    {
        // Supprimer du code mort est un ticket a part entiere : l'exiger accompagne d'une ecriture
        // obligerait a inventer un fichier.
        Poser("src/Mort.cs");
        Git("add", "-A");
        Git("-c", "user.name=T", "-c", "user.email=t@t.local", "commit", "-m", "avant");

        var resultat = await Pipeline().CommitFilesAsync(_run.Id, [], "retrait du code mort", ["src/Mort.cs"]);

        resultat.FilesDeleted.Should().ContainSingle().Which.Should().Be("src/Mort.cs");
        Git("ls-tree", "-r", "--name-only", "HEAD").Should().NotContain("Mort.cs");
    }

    [Fact]
    public async Task Une_classe_CSharp_repliee_sur_une_seule_ligne_est_refusee_avant_d_atteindre_le_depot()
    {
        // #96, cas réel du 14/08/2026 : 44 lignes dont une de 6 912 caractères, partie dans le dépôt
        // d'un client. Ça compilait, les tests passaient, la PR s'ouvrait. C'est exactement pour ce
        // genre de succès qu'il faut un refus : rien ici ne l'aurait signalé.
        var monoligne = "public class Recalcul { " + new string('x', 6900) + " }";

        var act = () => Pipeline().CommitFilesAsync(
            _run.Id, [new PluginFile("src/Services/Recalcul.cs", monoligne)], "objectif");

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("src/Services/Recalcul.cs").And.Contain("line 1");

        File.Exists(Path.Combine(_repo, "src", "Services", "Recalcul.cs")).Should()
            .BeFalse("un refus qui laisse quand meme le fichier sur le disque n'est pas un refus");
        Git("log", "--oneline").Should().NotContain("objectif");
    }

    [Fact]
    public async Task Un_JavaScript_minifie_passe_mais_ne_passe_pas_inapercu()
    {
        // La contrepartie légitime : une web resource minifiée est un usage réel. On ne bloque donc
        // pas — mais on le dit, sans quoi le garde-fou ne distinguerait plus le choix de l'accident.
        var resultat = await Pipeline().CommitFilesAsync(
            _run.Id,
            [new PluginFile("WebResources/Scripts/contoso_compte.js", "var a=1;" + new string('y', 600))],
            "script minifie");

        resultat.FilesWritten.Should().Contain("WebResources/Scripts/contoso_compte.js");
        resultat.FormattingWarnings.Should().NotBeNull()
            .And.Subject.Should().Contain(w => w.Contains("contoso_compte.js"));
        Git("ls-tree", "-r", "--name-only", "HEAD").Should().Contain("contoso_compte.js");
    }

    [Fact]
    public async Task Un_fichier_qui_REVIENT_a_une_version_deja_commitee_par_ce_run_est_refuse()
    {
        // #99. Le 14/08/2026, Visual Studio a reecrit sur le disque la version d'AVANT le ticket :
        // il avait les fichiers ouverts depuis avant les commits de l'agent. Un commit de plus et
        // l'evolution du ticket repartait a zero — ca compile, les tests passent, personne ne voit
        // rien. C'est le seul cas ou l'accident est quasi certain, donc le seul qu'on refuse.
        var v1 = "// version 1, ecrite par l'agent";
        var v2 = "// version 2, l'evolution du ticket";
        await Pipeline().CommitFilesAsync(_run.Id, [new PluginFile("src/Service.cs", v1)], "v1");
        await Pipeline().CommitFilesAsync(_run.Id, [new PluginFile("src/Service.cs", v2)], "v2");

        var act = () => Pipeline().CommitFilesAsync(_run.Id, [new PluginFile("src/Service.cs", v1)], "retour en arriere");

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("src/Service.cs").And.Contain("would be erased");
        (await File.ReadAllTextAsync(Path.Combine(_repo, "src", "Service.cs"))).Should().Contain("version 2");
    }

    [Fact]
    public async Task Une_version_INEDITE_passe_meme_si_elle_ressemble_a_un_retour_en_arriere()
    {
        // La contrepartie : l'outil ne devient pas un cliquet. Tant que le contenu n'est pas
        // exactement celui d'un commit du run, il passe — corriger un fichier reste possible.
        await Pipeline().CommitFilesAsync(_run.Id, [new PluginFile("src/Service.cs", "// v1")], "v1");
        await Pipeline().CommitFilesAsync(_run.Id, [new PluginFile("src/Service.cs", "// v2")], "v2");

        var resultat = await Pipeline().CommitFilesAsync(
            _run.Id, [new PluginFile("src/Service.cs", "// v1 corrigee")], "correction");

        resultat.FilesWritten.Should().Contain("src/Service.cs");
    }

    [Fact]
    public async Task An_empty_call_is_still_refused()
    {
        var act = () => Pipeline().CommitFilesAsync(_run.Id, [], "rien");

        await act.Should().ThrowAsync<ArgumentException>();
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
