using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Jobs;
using D365ConsultantAgent.Knowledge;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

public class MetadataSnapshotServiceTests
{
    private sealed class FakeGateway : DataverseGatewayStubBase
    {
        public override Task<IReadOnlyList<MetadataTableSnapshot>> RetrieveAllTablesAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MetadataTableSnapshot>>(
            [
                new MetadataTableSnapshot("account", "Account", null, false, true,
                    [new MetadataColumnSnapshot("name", "StringType", "Name", false, "SystemRequired")]),
                new MetadataTableSnapshot("cts_invoice", "Invoice", "Customer invoices", true, false,
                    [new MetadataColumnSnapshot("cts_delay", "IntegerType", "Delay", true, "None")]),
            ]);

        public override Task<IReadOnlyList<MetadataSolutionSnapshot>> ListSolutionsSnapshotAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MetadataSolutionSnapshot>>(
                [new MetadataSolutionSnapshot("Default", "Default", "1.0", false, "acmepub")]);

        public override Task<IReadOnlyList<MetadataFormSnapshot>> ListFormsSnapshotAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MetadataFormSnapshot>>(
                [new MetadataFormSnapshot(Guid.Parse("11111111-1111-1111-1111-111111111111"), "Main", "cts_invoice", 2, false, "<form/>")]);

        public override Task<IReadOnlyList<MetadataViewSnapshot>> ListViewsSnapshotAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MetadataViewSnapshot>>(
            [
                new MetadataViewSnapshot(
                    Guid.Parse("22222222-2222-2222-2222-222222222222"), "Active", "cts_invoice", false, "<fetch/>",
                    IsDefault: true, QueryType: "main"),

                // Une vue de recherche portant elle aussi `isdefault` : c'est le cas qui rend le
                // drapeau seul insuffisant, puisqu'il vaut PAR querytype (#123).
                new MetadataViewSnapshot(
                    Guid.Parse("22222222-2222-2222-2222-222222222223"), "Invoice Lookup", "cts_invoice", false, "<fetch/>",
                    IsDefault: true, QueryType: "lookup"),
            ]);

        public override Task<IReadOnlyList<MetadataPluginStepSnapshot>> ListPluginStepsSnapshotAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MetadataPluginStepSnapshot>>([]);

        public override Task<IReadOnlyList<MetadataFlowSnapshot>> ListFlowsSnapshotAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MetadataFlowSnapshot>>(
                [new MetadataFlowSnapshot(Guid.Parse("33333333-3333-3333-3333-333333333333"), "Reminder flow", "cts_invoice", "activated")]);

        public override Task<IReadOnlyList<MetadataBusinessRuleSnapshot>> ListBusinessRulesSnapshotAsync(CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<MetadataBusinessRuleSnapshot>>(
            [
                // Liee a UN formulaire, et sa logique masque une colonne : c'est le cas de terrain
                // qu'on veut pouvoir retrouver.
                new MetadataBusinessRuleSnapshot(
                    Guid.Parse("44444444-4444-4444-4444-444444444444"),
                    "Hide discount when unapproved", "cts_invoice", "activated", "organization",
                    Guid.Parse("11111111-1111-1111-1111-111111111111"),
                    "{\"steps\":[{\"action\":\"SetVisibility\",\"attribute\":\"cts_discount\",\"value\":false}]}"),
                new MetadataBusinessRuleSnapshot(
                    Guid.Parse("55555555-5555-5555-5555-555555555555"),
                    "Table wide rule", "cts_invoice", "draft", "organization", null, null),
            ]);
    }

    private sealed class FakeStore : IKnowledgeStore
    {
        public IReadOnlyList<KnowledgeComponentRecord>? LastReplace { get; private set; }

        public Task<KnowledgeSnapshotInfo> ReplaceSnapshotAsync(IReadOnlyList<KnowledgeComponentRecord> components, IReadOnlyCollection<string>? componentTypeScope = null, CancellationToken ct = default)
        {
            LastReplace = components;
            return Task.FromResult(new KnowledgeSnapshotInfo(Guid.NewGuid(), DateTime.UtcNow, components.Count));
        }

        public Task<KnowledgeSnapshotInfo?> GetLatestSnapshotAsync(CancellationToken ct = default) =>
            Task.FromResult<KnowledgeSnapshotInfo?>(null);

        public Task<IReadOnlyList<KnowledgeSearchHit>> SearchAsync(KnowledgeSearchQuery query, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<string?> GetComponentDefinitionAsync(string t, string n, string? p = null, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class InMemoryArtifacts : IArtifactStore
    {
        public List<string> Saved { get; } = [];

        public async Task<string> SaveAsync(ArtifactLocation location, Stream content, string contentType = "application/octet-stream", CancellationToken ct = default)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, ct);
            var reference = $"t/{location.WorkItemId}/{location.Name}";
            Saved.Add(reference);
            return reference;
        }

        public Task<Stream> OpenReadAsync(string reference, CancellationToken ct = default) => throw new NotSupportedException();

        public Task<bool> ExistsAsync(string reference, CancellationToken ct = default) => Task.FromResult(Saved.Contains(reference));
    }

    private sealed class CapturingGit : IGitSnapshotWriter
    {
        public List<(string Repo, string Path, string Message)> Commits { get; } = [];

        public Task<GitCommitResult> CommitAsync(string repoPath, string relativePath, string message, CancellationToken ct = default)
        {
            Commits.Add((repoPath, relativePath, message));
            return Task.FromResult(new GitCommitResult("abc123", true));
        }

        public Task CheckoutBranchAsync(string repoPath, string branch, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

    public Task<string?> TryPushAsync(string repoPath, string branch, CancellationToken ct = default) =>
        Task.FromResult<string?>(null);

    public Task CheckoutTicketBranchAsync(string repoPath, string branch, CancellationToken ct = default) =>
        CheckoutBranchAsync(repoPath, branch, ct);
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

    private static MetadataSnapshotService CreateService(
        FakeStore store, CapturingGit git, InMemoryArtifacts artifacts, NoopJournal journal, string? repoPath)
    {
        return new MetadataSnapshotService(
            new FakeGateway(), store, artifacts, journal, new NoopUsage(), git,
            new SnapshotOptions { RepoPath = repoPath }, TimeProvider.System);
    }

    [Fact]
    public async Task Snapshot_loads_all_component_kinds_and_archives()
    {
        var store = new FakeStore();
        var git = new CapturingGit();
        var journal = new NoopJournal();
        var repoPath = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repoPath);

        var result = await CreateService(store, git, new InMemoryArtifacts(), journal, repoPath).RunSnapshotAsync();

        result.ComponentCount.Should().Be(9, "2 tables + 1 solution + 1 form + 2 views + 1 flow + 2 business rules");
        store.LastReplace!.Select(r => r.ComponentType).Distinct()
            .Should().BeEquivalentTo(["table", "solution", "form", "view", "flow", "businessrule"]);
        store.LastReplace.Should().Contain(r => r.ComponentType == "view" && r.ParentTable == "cts_invoice");
        git.Commits.Should().ContainSingle().Which.Path.Should().Be("metadata");
        File.Exists(Path.Combine(repoPath, "metadata", "tables", "cts_invoice.json")).Should().BeTrue();
        journal.Entries.Should().ContainSingle(e => e.ToolName == "run_metadata_snapshot");
        result.GitChanged.Should().BeTrue();

        Directory.Delete(repoPath, recursive: true);
    }


    [Fact]
    public async Task Une_vue_indexee_dit_si_elle_est_la_vue_par_defaut_et_a_quoi_elle_sert()
    {
        // #123, ticket 204 du 21/08 : l'agent devait ajouter une colonne à « la vue par défaut » et
        // rien ne la désignait. Il a visé Active Expenses PAR CONVENTION, en le signalant comme une
        // hypothèse — comportement correct, mais la livraison reposait sur une supposition.
        var store = new FakeStore();

        await CreateService(store, new CapturingGit(), new InMemoryArtifacts(), new NoopJournal(), null)
            .RunSnapshotAsync();

        var vues = store.LastReplace!.Where(r => r.ComponentType == "view").ToList();

        vues.Should().Contain(r => r.Name == "Active" && r.DataJson.Contains("\"IsDefault\": true")
            && r.DataJson.Contains("\"QueryType\": \"main\""));

        // Et la nuance qui rend le drapeau seul insuffisant : une vue de recherche peut le porter
        // aussi. « La vue par défaut » au sens courant, c'est isDefault ET queryType = main.
        vues.Should().Contain(r => r.Name == "Invoice Lookup"
            && r.DataJson.Contains("\"IsDefault\": true")
            && r.DataJson.Contains("\"QueryType\": \"lookup\""));
    }

    [Fact]
    public async Task A_business_rule_is_indexed_under_its_own_type_never_as_a_flow()
    {
        // Regles metier et flux vivent dans la MEME table Dataverse (`workflow`), distingues par
        // leur categorie. Les confondre dans l'index rendrait le diagnostic inutilisable : un agent
        // dirait « quelque chose dans workflow » la ou le consultant a besoin d'entendre « une
        // regle metier ».
        var store = new FakeStore();

        await CreateService(store, new CapturingGit(), new InMemoryArtifacts(), new NoopJournal(), null).RunSnapshotAsync();

        var rules = store.LastReplace!.Where(r => r.ComponentType == "businessrule").ToList();
        rules.Should().HaveCount(2);
        rules.Should().OnlyContain(r => r.ParentTable == "cts_invoice");
        store.LastReplace!.Where(r => r.ComponentType == "flow")
            .Should().ContainSingle().Which.Name.Should().Be("Reminder flow");
    }

    [Fact]
    public async Task The_rule_logic_is_indexed_so_the_column_it_touches_can_be_found()
    {
        // LE test de cet increment. Sans la logique dans la charge utile, on saurait qu'une regle
        // existe sans jamais savoir quelle colonne elle touche — ce qui ne repond a aucune question
        // de diagnostic. L'index cherche en texte integral dans cette charge utile : c'est ce qui
        // rend « quelles regles metier touchent cts_discount » repondable.
        var store = new FakeStore();

        await CreateService(store, new CapturingGit(), new InMemoryArtifacts(), new NoopJournal(), null).RunSnapshotAsync();

        var porteuse = store.LastReplace!.Single(r => r.ComponentType == "businessrule" && r.Name.StartsWith("Hide"));
        porteuse.DataJson.Should().Contain("cts_discount",
            "c'est en cherchant le nom de la colonne qu'on retrouve la regle qui la masque");
        porteuse.DataJson.Should().Contain("SetVisibility");
    }

    [Fact]
    public async Task A_rule_bound_to_a_form_is_distinguishable_from_a_table_wide_one()
    {
        // `formid` porte cette distinction, pas `scope` (qui vaut user/businessunit/organization).
        // Une colonne remplie en vue mais vide sur un ecran ne peut venir que d'une regle liee a CET
        // ecran : sans ce champ, le diagnostic partirait dans la mauvaise direction.
        var store = new FakeStore();

        await CreateService(store, new CapturingGit(), new InMemoryArtifacts(), new NoopJournal(), null).RunSnapshotAsync();

        var liee = store.LastReplace!.Single(r => r.ComponentType == "businessrule" && r.Name.StartsWith("Hide"));
        var globale = store.LastReplace!.Single(r => r.ComponentType == "businessrule" && r.Name.StartsWith("Table"));

        liee.DataJson.Should().Contain("11111111-1111-1111-1111-111111111111", "la regle nomme le formulaire auquel elle est liee");
        globale.DataJson.Should().Contain("\"FormId\": null", "une regle de table entiere n'en nomme aucun");
    }

    [Fact]
    public async Task Normalized_files_are_deterministic_across_runs()
    {
        var repoPath = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(repoPath);
        var service = CreateService(new FakeStore(), new CapturingGit(), new InMemoryArtifacts(), new NoopJournal(), repoPath);

        await service.RunSnapshotAsync();
        var firstRun = ReadAll(repoPath);
        await service.RunSnapshotAsync();
        var secondRun = ReadAll(repoPath);

        secondRun.Should().BeEquivalentTo(firstRun, "identical metadata must produce byte-identical files (Git idempotency)");

        Directory.Delete(repoPath, recursive: true);
    }

    [Fact]
    public async Task Git_is_skipped_when_no_repo_is_configured()
    {
        var git = new CapturingGit();

        var result = await CreateService(new FakeStore(), git, new InMemoryArtifacts(), new NoopJournal(), repoPath: null)
            .RunSnapshotAsync();

        git.Commits.Should().BeEmpty();
        result.CommitId.Should().BeNull();
        result.ArtifactRef.Should().NotBeNullOrWhiteSpace("the archive is produced even without a repo");
    }

    private static Dictionary<string, string> ReadAll(string repoPath) =>
        Directory.EnumerateFiles(Path.Combine(repoPath, "metadata"), "*.json", SearchOption.AllDirectories)
            .ToDictionary(f => Path.GetRelativePath(repoPath, f), File.ReadAllText);
}
