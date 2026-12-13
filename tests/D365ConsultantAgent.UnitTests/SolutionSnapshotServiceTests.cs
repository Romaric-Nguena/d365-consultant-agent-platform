using System.Diagnostics;
using System.Text;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class SolutionSnapshotServiceTests : IDisposable
{
    private sealed class FakeRuns : IRunLifecycleService
    {
        public Run? Run { get; set; }

        public Task<Run?> GetAsync(Guid runId, CancellationToken ct = default) =>
            Task.FromResult(Run?.Id == runId ? Run : null);

        public Task<Run> StartRunAsync(string w, RunType t = RunType.Bug, string? s = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<Run> TransitionAsync(Guid r, RunState t, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class FakeRunRepository : IRunRepository
    {
        public int Updates { get; private set; }

        public Task<Run> AddAsync(Run run, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<Run?> GetAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<IReadOnlyList<Run>> ListAsync(RunState? state = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task UpdateAsync(Run run, CancellationToken ct = default)
        {
            Updates++;
            return Task.CompletedTask;
        }

        public Task DeleteAsync(Guid id, CancellationToken ct = default) => throw new NotSupportedException();
    }

    private sealed class FakeGateway : DataverseGatewayStubBase
    {
        public int Exports { get; private set; }

        public override Task<byte[]> ExportSolutionAsync(string solutionUniqueName, CancellationToken cancellationToken = default)
        {
            Exports++;
            return Task.FromResult(Encoding.UTF8.GetBytes($"zip:{solutionUniqueName}:{Exports}"));
        }
    }

    private sealed class InMemoryArtifacts : IArtifactStore
    {
        public Dictionary<string, byte[]> Saved { get; } = [];

        public async Task<string> SaveAsync(ArtifactLocation location, Stream content, string contentType = "application/octet-stream", CancellationToken ct = default)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, ct);
            var reference = $"t/{location.WorkItemId}/{location.RunId:D}/{location.Name}";
            Saved[reference] = buffer.ToArray();
            return reference;
        }

        public Task<Stream> OpenReadAsync(string reference, CancellationToken ct = default) =>
            Task.FromResult<Stream>(new MemoryStream(Saved[reference]));

        public Task<bool> ExistsAsync(string reference, CancellationToken ct = default) =>
            Task.FromResult(Saved.ContainsKey(reference));
    }

    private sealed class FakeUnpacker : ISolutionUnpacker
    {
        public async Task UnpackAsync(string zipPath, string outputDirectory, CancellationToken ct = default)
        {
            var content = await File.ReadAllBytesAsync(zipPath, ct);
            await File.WriteAllTextAsync(
                Path.Combine(outputDirectory, "solution.xml"), Encoding.UTF8.GetString(content), ct);
        }
    }

    private sealed class NoopJournal : IActionLogStore
    {
        public List<ActionLogEntry> Entries { get; } = [];

        public Task<ActionLogEntry> AppendAsync(ActionLogEntry e, CancellationToken ct = default)
        {
            Entries.Add(e);
            return Task.FromResult(e);
        }

        public Task<IReadOnlyList<ActionLogEntry>> GetByRunAsync(Guid r, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ActionLogEntry>>([]);

        public Task<string?> LastWriteToolSinceAsync(DateTime d, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);
    }

    private sealed class NoopUsage : IUsageRecorder
    {
        public Task RecordAsync(UsageKind k, decimal q, string u, Guid? r = null, string? w = null, string? m = null, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private readonly string _repoPath = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N"));
    private readonly FakeRuns _runs = new();
    private readonly FakeRunRepository _runRepository = new();
    private readonly FakeGateway _gateway = new();
    private readonly InMemoryArtifacts _artifacts = new();
    private readonly NoopJournal _journal = new();

    public SolutionSnapshotServiceTests()
    {
        Directory.CreateDirectory(_repoPath);
        RunGit("init");
    }

    public void Dispose()
    {
        try
        {
            Directory.Delete(_repoPath, recursive: true);
        }
        catch
        {
            // Git may hold transient locks on Windows; temp dirs get cleaned by the OS anyway.
        }
    }

    private void RunGit(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _repoPath, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        p.WaitForExit();
        p.ExitCode.Should().Be(0, p.StandardError.ReadToEnd());
    }

    /// <summary>Interroge le vrai dépôt d'essai : la branche courante est une propriété de git.</summary>
    private string Git(params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _repoPath, RedirectStandardOutput = true };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return output;
    }

    private string GitLog()
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = _repoPath, RedirectStandardOutput = true };
        psi.ArgumentList.Add("log");
        psi.ArgumentList.Add("--oneline");
        using var p = Process.Start(psi)!;
        var output = p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        return output;
    }

    private SolutionSnapshotService CreateService(string? repoPath) => new(
        _runs, _runRepository, _gateway, _artifacts, _journal, new NoopUsage(),
        new FakeUnpacker(), new GitCliSnapshotWriter(),
        new LocalWorkspace(repoPath!), TimeProvider.System);

    private Run ArrangeRun()
    {
        var run = new Run { WorkItemId = "WI-1001", FixSolutionUniqueName = "FIX_CTS_WI1001_delai" };
        _runs.Run = run;
        return run;
    }

    [Fact]
    public async Task Capturer_une_solution_EXISTANTE_l_archive_sans_toucher_a_l_environnement()
    {
        // #78. Le 05/08, l'environnement jetable d'un client a du etre remplace en urgence : il
        // n'existait AUCUN chemin pour figer une solution existante — export_solution ne connait
        // que la FIX du run.
        var run = ArrangeRun();

        var resultat = await CreateService(repoPath: null).CaptureAsync(run.Id, "ContosoCore");

        resultat.SolutionUniqueName.Should().Be("ContosoCore");
        resultat.SizeBytes.Should().BeGreaterThan(0, "une capture vide serait un faux succes");
        _artifacts.Saved.Keys.Should().ContainSingle(k => k.Contains("captures/ContosoCore-"));
        _journal.Entries.Should().Contain(e => e.ToolName == "capture_solution");
    }

    [Fact]
    public async Task Capturer_ne_demande_AUCUNE_solution_FIX()
    {
        // Le besoin se presente avant d'avoir construit quoi que ce soit : exiger une FIX
        // reviendrait a ne pouvoir figer un environnement qu'apres avoir commence a le modifier.
        _runs.Run = new Run { WorkItemId = "WI-1002" };

        var resultat = await CreateService(repoPath: null).CaptureAsync(_runs.Run.Id, "ContosoCore");

        resultat.ArtifactRef.Should().NotBeNullOrWhiteSpace();
    }

    [Fact]
    public async Task Un_nom_de_solution_VIDE_est_refuse_en_disant_lequel_on_attend()
    {
        var run = ArrangeRun();

        var act = () => CreateService(repoPath: null).CaptureAsync(run.Id, "   ");

        (await act.Should().ThrowAsync<ArgumentException>())
            .Which.Message.Should().Contain("UNIQUE", "la confusion avec le nom d'affichage est la plus frequente");
    }

    [Fact]
    public async Task Snapshot_exports_unpacks_and_commits_under_tickets()
    {
        var run = ArrangeRun();
        var service = CreateService(_repoPath);

        var result = await service.SnapshotAsync(run.Id, "before");

        result.Changed.Should().BeTrue();
        result.CommitId.Should().NotBeNullOrWhiteSpace();
        result.RepoRelativePath.Should().Be("tickets/WI1001/before");
        File.Exists(Path.Combine(_repoPath, "tickets", "WI1001", "before", "solution.xml")).Should().BeTrue();
        _artifacts.Saved.Keys.Should().ContainSingle(k => k.Contains("exports/before-"));
        GitLog().Should().Contain("FIX snapshot before");

        // Le snapshot atterrit sur la branche de livraison du ticket — celle que la pull request
        // ouvrira. Sur la branche par défaut, la PR ne le verrait pas et la livraison se réduirait
        // au rapport (constaté le 03/08/2026 en livrant T5).
        Git("rev-parse", "--abbrev-ref", "HEAD").Trim().Should().Be("fix/WI1001");

        // Ce dépôt d'essai n'a pas de distant : la poussée échoue pour de vrai, et c'est justement
        // ce qu'on veut voir tracé. Sans cette trace, « livré » pourrait se dire d'un travail resté
        // sur le poste du consultant.
        _journal.Entries.Should().HaveCount(2).And.OnlyContain(e => e.ToolName == "unpack_to_git");
        _journal.Entries.Should().Contain(e => e.PayloadJson!.Contains("pushRefused"));
    }

    [Fact]
    public async Task Ensure_before_runs_once_then_noops()
    {
        var run = ArrangeRun();
        var service = CreateService(_repoPath);

        var first = await service.EnsureBeforeSnapshotAsync(run.Id);
        var second = await service.EnsureBeforeSnapshotAsync(run.Id);

        first.Should().NotBeNull();
        second.Should().BeNull("the before snapshot is taken once per run");
        run.BeforeSnapshotAtUtc.Should().NotBeNull();
        _runRepository.Updates.Should().Be(1);
        _gateway.Exports.Should().Be(1);
    }

    [Fact]
    public async Task Disabled_when_no_repo_is_configured()
    {
        var run = ArrangeRun();
        var service = CreateService(repoPath: null);

        service.Enabled.Should().BeFalse();
        (await service.EnsureBeforeSnapshotAsync(run.Id)).Should().BeNull();

        // Le message ne nomme plus un réglage d'hôte (`RepoPath`) mais l'endroit où le dépôt de
        // livraison d'un client se déclare réellement — et rappelle sur quelle machine le
        // dépaquetage s'exécute, la question qui a coûté le plus de temps le 03/08.
        var act = () => service.SnapshotAsync(run.Id, "after");
        var message = (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message;
        message.Should().Contain("console").And.Contain("consultant's workstation");
    }

    [Fact]
    public async Task Export_alone_stores_the_zip_as_artifact()
    {
        var run = ArrangeRun();
        var service = CreateService(repoPath: null);

        var result = await service.ExportAsync(run.Id);

        _artifacts.Saved[result.ArtifactRef].Should().NotBeEmpty();
        _journal.Entries.Should().ContainSingle(e => e.ToolName == "export_solution");
    }

    [Fact]
    public async Task Unknown_label_is_refused()
    {
        var run = ArrangeRun();
        var service = CreateService(_repoPath);

        var act = () => service.SnapshotAsync(run.Id, "middle");

        await act.Should().ThrowAsync<ArgumentException>();
    }
}
