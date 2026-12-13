using System.Text;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Jobs;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class DeliveryReportServiceTests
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

    private sealed class FakeJournal : IActionLogStore
    {
        public List<ActionLogEntry> Entries { get; } = [];

        public Task<ActionLogEntry> AppendAsync(ActionLogEntry e, CancellationToken ct = default)
        {
            Entries.Add(e);
            return Task.FromResult(e);
        }

        public Task<IReadOnlyList<ActionLogEntry>> GetByRunAsync(Guid r, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<ActionLogEntry>>(Entries);

        public Task<string?> LastWriteToolSinceAsync(DateTime d, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);
    }

    private sealed class FakeArtifacts : IArtifactStore
    {
        public ArtifactLocation? Saved { get; private set; }

        public string? Content { get; private set; }

        public Task<string> SaveAsync(ArtifactLocation location, Stream content, string contentType = "application/octet-stream", CancellationToken ct = default)
        {
            Saved = location;
            using var reader = new StreamReader(content, Encoding.UTF8);
            Content = reader.ReadToEnd();
            return Task.FromResult($"tenant/{location.WorkItemId}/{location.RunId}/{location.Name}");
        }

        /// <summary>#16 : les artefacts que le rapport doit RELIRE — le plan approuve, notamment.</summary>
        public Dictionary<string, string> Stockes { get; } = [];

        public Task<Stream> OpenReadAsync(string reference, CancellationToken ct = default) =>
            Stockes.TryGetValue(reference, out var contenu)
                ? Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(contenu)))
                : throw new KeyNotFoundException(reference);

        public Task<bool> ExistsAsync(string reference, CancellationToken ct = default) => Task.FromResult(true);
    }

    private sealed class FakeGit : IGitSnapshotWriter
    {
        public (string Repo, string Path, string Message)? Committed { get; private set; }

        public Task<GitCommitResult> CommitAsync(string repoPath, string relativePath, string message, CancellationToken ct = default)
        {
            Committed = (repoPath, relativePath, message);
            return Task.FromResult(new GitCommitResult("abc123", true));
        }

        public Task CheckoutBranchAsync(string repoPath, string branch, CancellationToken ct = default) => Task.CompletedTask;

    public Task<string?> TryPushAsync(string repoPath, string branch, CancellationToken ct = default) =>
        Task.FromResult<string?>(null);

    public Task CheckoutTicketBranchAsync(string repoPath, string branch, CancellationToken ct = default) =>
        CheckoutBranchAsync(repoPath, branch, ct);
    }

    private readonly FakeRuns _runs = new();
    private readonly FakeJournal _journal = new();
    private readonly FakeArtifacts _artifacts = new();
    private readonly FakeGit _git = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N"));

    private Run ArrangeRun()
    {
        var run = new Run { WorkItemId = "WI-77", FixSolutionUniqueName = "FIX_FFT_WI77_delai" };
        _runs.Run = run;
        _journal.Entries.AddRange(
        [
            new ActionLogEntry { RunId = run.Id, WorkItemId = "WI-77", ToolName = "record_approval", PayloadJson = """{"gate":"g1","planHash":"abc"}""" },
            new ActionLogEntry { RunId = run.Id, WorkItemId = "WI-77", ToolName = "create_column", PayloadJson = """{"schemaName":"fft_delayint"}""" },
            new ActionLogEntry { RunId = run.Id, WorkItemId = "WI-77", ToolName = "run_solution_checker", PayloadJson = """{"verdict":"pass"}""", ArtifactRef = "tenant/WI-77/x/checker.sarif" },
        ]);
        return run;
    }

    private DeliveryReportService CreateService(string? repoPath) => new(
        _runs, _journal, _artifacts, _git,
        new LocalWorkspace(repoPath!),
        TimeProvider.System);

    [Fact]
    public async Task Le_rapport_rend_le_PLAN_approuve_en_clair()
    {
        // #16 — « chaque agent produit un artefact versionne, pas seulement un message de chat ».
        // Le plan G1 EST cet artefact : il porte le raisonnement qui justifie la livraison (sur le
        // ticket 201, le diagnostic tire des traces et le verdict « symptome infirme »). Il etait
        // archive et illisible : le rapport n'en montrait qu'un hash tronque.
        var run = new Run { WorkItemId = "WI-78", FixSolutionUniqueName = "FIX_FFT_WI78_analyse" };
        _runs.Run = run;
        _artifacts.Stockes["tenant/WI-78/plans/g1.json"] =
            """{"diagnostic":{"verdict":"infirme","preuve":"trois executions en succes"},"etapes":[{"n":1}]}""";
        _journal.Entries.Add(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = "WI-78",
            ToolName = "record_approval",
            PayloadJson = """{"gate":"g1","planHash":"abc","planArtifactRef":"tenant/WI-78/plans/g1.json"}""",
        });

        var report = await CreateService(repoPath: null).GenerateAsync(run.Id);

        report.Markdown.Should().Contain("Approved plan")
            .And.Contain("infirme", "c'est le raisonnement qu'on cherchait a ne pas perdre")
            .And.Contain("trois executions en succes");
        report.Markdown.Should().Contain("\"verdict\": \"infirme\"",
            "remis en forme : un plan sur une ligne serait aussi illisible que le blob qu'il remplace");
    }

    [Fact]
    public async Task Un_plan_ILLISIBLE_ne_fait_pas_echouer_le_rapport()
    {
        // Le rapport de livraison est ce qui reste quand tout le reste est oublie : il ne doit
        // jamais tomber parce qu'un artefact manque. La preuve d'integrite, c'est le hash — pas
        // notre capacite a relire le fichier.
        var run = new Run { WorkItemId = "WI-79" };
        _runs.Run = run;
        _journal.Entries.Add(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = "WI-79",
            ToolName = "record_approval",
            PayloadJson = """{"gate":"g1","planHash":"abc","planArtifactRef":"tenant/WI-79/plans/absent.json"}""",
        });

        var report = await CreateService(repoPath: null).GenerateAsync(run.Id);

        report.Markdown.Should().Contain("Approvals").And.NotContain("Approved plan");
    }

    [Fact]
    public async Task Report_aggregates_journal_quality_and_references_and_is_archived()
    {
        var run = ArrangeRun();
        Directory.CreateDirectory(_root);

        try
        {
            var report = await CreateService(_root).GenerateAsync(run.Id);

            report.WorkItemId.Should().Be("WI-77");
            report.Markdown.Should()
                .Contain("Delivery report — WI-77")
                .And.Contain(run.Id.ToString())
                .And.Contain("FIX_FFT_WI77_delai")
                .And.Contain("create_column")
                .And.Contain("verdict")
                .And.Contain("checker.sarif");
            report.ArtifactRef.Should().EndWith("delivery-report.md");
            _artifacts.Saved!.Value.Name.Should().Be("delivery-report.md");

            report.RepoRelativePath.Should().Be("tickets/WI-77/delivery-report.md");
            report.CommitId.Should().Be("abc123");
            File.Exists(Path.Combine(_root, "tickets", "WI-77", "delivery-report.md")).Should().BeTrue();
            _git.Committed!.Value.Message.Should().Contain("WI-77");
        }
        finally
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Without_a_customizations_repo_the_report_is_artifact_only()
    {
        var run = ArrangeRun();

        var report = await CreateService(repoPath: null).GenerateAsync(run.Id);

        report.ArtifactRef.Should().NotBeNullOrEmpty();
        report.RepoRelativePath.Should().BeNull();
        report.CommitId.Should().BeNull();
        _git.Committed.Should().BeNull("no repo configured, nothing to commit");
    }
}
