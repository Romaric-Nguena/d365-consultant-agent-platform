using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// ADR-022 — patch cible d'une source d'app canvas dans le depot du client, puis commit.
///
/// <para>Le chemin est celui du C# d'un plugin, deliberement : aucun mecanisme de deploiement
/// nouveau. Ces tests portent surtout sur les <b>refus</b> et sur le fait que le diff reste d'une
/// ligne — c'est ce qui rend la relecture en pull request possible.</para>
/// </summary>
public class CanvasSourcePatchTests : IDisposable
{
    private const string Source = """
    Screens:
      Accueil:
        Properties:
          Fill: =RGBA(255, 255, 255, 1)
        Children:
          - Titre:
              Control: Label@2.5.1
              Properties:
                Text: ="Bonjour"
    """;

    private const string Chemin = "canvas/NoteDeFrais/Src/Accueil.pa.yaml";

    private readonly string _repo = Path.Combine(Path.GetTempPath(), "d365agent-canvas", Guid.NewGuid().ToString("N"));
    private readonly Run _run = new() { WorkItemId = "777" };

    private sealed class FakeRuns(Run run) : IRunLifecycleService
    {
        public Task<Run?> GetAsync(Guid runId, CancellationToken ct = default) => Task.FromResult<Run?>(run);

        public Task<Run> StartRunAsync(string w, RunType t = RunType.Bug, string? s = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Run> TransitionAsync(Guid r, RunState t, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class Journal : IActionLogStore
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

    private sealed class NoArtifacts : IArtifactStore
    {
        public Task<string> SaveAsync(ArtifactLocation l, Stream c, string t = "application/octet-stream", CancellationToken ct = default) =>
            Task.FromResult("x");

        public Task<Stream> OpenReadAsync(string r, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<bool> ExistsAsync(string r, CancellationToken ct = default) => Task.FromResult(false);
    }

    private readonly Journal _journal = new();

    private PluginPipeline Pipeline() => new(
        new FakeRuns(_run), new GitCliSnapshotWriter(), new NoArtifacts(), _journal, new NoopUsage(),
        new PluginPipelineOptions(), new LocalWorkspace(_repo));

    public CanvasSourcePatchTests()
    {
        Directory.CreateDirectory(_repo);
        Git("init", "--initial-branch=main");
        Poser(Chemin, Source);
        Git("add", "-A");
        Git("-c", "user.name=T", "-c", "user.email=t@t.local", "commit", "-m", "socle");
    }

    private void Poser(string relatif, string contenu)
    {
        var chemin = Path.Combine(_repo, relatif.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(chemin)!);
        File.WriteAllText(chemin, contenu);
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

    private Task<CanvasSourcePatchResult> Patch(
        string control = "Titre", string propriete = "Text", string formule = """="Bonsoir" """,
        string chemin = Chemin) =>
        Pipeline().PatchCanvasSourceAsync(
            _run.Id, new CanvasSourcePatchInput(chemin, control, propriete, formule.Trim()));

    [Fact]
    public async Task Le_patch_change_UNE_ligne_et_journalise_l_ancienne_formule()
    {
        var resultat = await Patch();

        resultat.PreviousFormula.Should().Be("""="Bonjour" """.Trim());
        resultat.CommitId.Should().NotBeNullOrWhiteSpace();

        var relu = File.ReadAllText(Path.Combine(_repo, Chemin.Replace('/', Path.DirectorySeparatorChar)));
        relu.Should().Contain("""Text: ="Bonsoir" """.Trim())
            .And.Contain("Fill: =RGBA(255, 255, 255, 1)", "le reste du fichier est intact");

        // Un patch cible doit pouvoir se defaire : le journal porte donc l'ancienne valeur.
        _journal.Entrees.Should().Contain(e =>
            e.ToolName == "patch_canvas_source" && e.PayloadJson!.Contains("Bonjour"));
    }

    [Fact]
    public async Task Le_diff_git_tient_en_UNE_ligne()
    {
        // C'est la raison d'etre du patch textuel : une reecriture du fichier rendrait la relecture
        // en pull request inutile, et le format canvas existe justement pour eviter ce bruit.
        await Patch();

        var diff = Git("diff", "HEAD~1", "HEAD", "--unified=0");
        diff.Split('\n').Count(l => l.StartsWith('+') && !l.StartsWith("+++")).Should().Be(1);
        diff.Split('\n').Count(l => l.StartsWith('-') && !l.StartsWith("---")).Should().Be(1);
    }

    [Fact]
    public async Task Un_fichier_qui_n_est_PAS_un_pa_yaml_est_refuse()
    {
        // Les JSON d'un .msapp ne sont pas stables entre sauvegarde et rechargement : les modifier
        // serait perdre le travail sans avertissement.
        Poser("canvas/NoteDeFrais/Src/Accueil.json", "{}");

        var act = () => Patch(chemin: "canvas/NoteDeFrais/Src/Accueil.json");

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("not stable");
    }

    [Fact]
    public async Task Un_pa_yaml_HORS_du_dossier_Src_est_refuse()
    {
        Poser("canvas/NoteDeFrais/Autre/Accueil.pa.yaml", Source);

        var act = () => Patch(chemin: "canvas/NoteDeFrais/Autre/Accueil.pa.yaml");

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("Src");
    }

    [Fact]
    public async Task Un_fichier_ABSENT_explique_que_c_est_une_CONFIGURATION_et_non_un_defaut()
    {
        // Sans cette phrase, l'agent conclurait que D365ConsultantAgent est casse alors que le client n'a
        // simplement pas active l'integration Git — ou n'a pas publie son app.
        var act = () => Patch(chemin: "canvas/Inexistante/Src/Ecran.pa.yaml");

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("Git integration").And.Contain("published")
            .And.Contain("not a defect");
    }

    [Fact]
    public async Task Un_chemin_qui_SORT_du_depot_est_refuse()
    {
        var act = () => Patch(chemin: "../ailleurs/Src/Ecran.pa.yaml");

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("escapes the client's repository");
    }

    [Fact]
    public async Task Un_refus_du_patcher_est_JOURNALISE_comme_refus_et_ne_commite_rien()
    {
        var avant = Git("rev-parse", "HEAD").Trim();

        var act = () => Patch(control: "Inconnu");

        await act.Should().ThrowAsync<PluginPipelineException>();

        Git("rev-parse", "HEAD").Trim().Should().Be(avant, "rien n'a ete commite");
        _journal.Entrees.Should().Contain(e =>
            e.ToolName == "patch_canvas_source" && e.Outcome == ActionOutcome.Refused);
    }

    [Fact]
    public async Task Un_fichier_portant_un_CODE_COMPONENT_est_refuse_avant_toute_ecriture()
    {
        const string avecPcf = """
        Screens:
          Carte:
            Children:
              - Plan:
                  Control: contoso_Contoso.MapControl
                  Properties:
                    Zoom: =12
        """;
        Poser("canvas/NoteDeFrais/Src/Carte.pa.yaml", avecPcf);
        Git("add", "-A");
        Git("-c", "user.name=T", "-c", "user.email=t@t.local", "commit", "-m", "carte");

        var act = () => Patch(control: "Plan", propriete: "Zoom", formule: "=14",
            chemin: "canvas/NoteDeFrais/Src/Carte.pa.yaml");

        (await act.Should().ThrowAsync<PluginPipelineException>())
            .Which.Message.Should().Contain("code component");
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_repo))
            {
                foreach (var f in Directory.EnumerateFiles(_repo, "*", SearchOption.AllDirectories))
                {
                    File.SetAttributes(f, FileAttributes.Normal);
                }

                Directory.Delete(_repo, recursive: true);
            }
        }
        catch (IOException)
        {
            // Un verrou residuel de git ne doit pas faire echouer le test qui vient de passer.
        }

        GC.SuppressFinalize(this);
    }
}
