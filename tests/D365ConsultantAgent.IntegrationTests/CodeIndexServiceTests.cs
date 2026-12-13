using System.Diagnostics;
using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Jobs;
using D365ConsultantAgent.Knowledge;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-203 acceptance criterion on real PostgreSQL + real git: searching a handler by entity or
/// message name returns the file and a code excerpt; the code index and the metadata snapshot
/// coexist (scoped replace).
/// </summary>
[Collection("postgres")]
public class CodeIndexServiceTests : IAsyncLifetime
{
    private sealed class NoopJournal : IActionLogStore
    {
        public Task<ActionLogEntry> AppendAsync(ActionLogEntry e, CancellationToken ct = default) => Task.FromResult(e);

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

    private const string Tenant = "code_idx";

    private readonly PostgresContainerFixture _fixture;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "d365agent-tests", Guid.NewGuid().ToString("N"));
    private ControlPlaneDbContext? _db;
    private CodeIndexService? _service;

    public CodeIndexServiceTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async Task InitializeAsync()
    {
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(Tenant);
        _db = new ControlPlaneDbContext(ControlPlaneDbContextOptionsFactory.Create(_fixture.ConnectionString, Tenant));

        // A synthetic "ADO" repo with two plugin files.
        var repo = Path.Combine(_root, "plugins-repo");
        Directory.CreateDirectory(Path.Combine(repo, "Quotes"));
        File.WriteAllText(Path.Combine(repo, "Quotes", "QuotePostUpdatePlugin.cs"), """
            namespace Acme.Plugins.Quotes
            {
                public class QuotePostUpdatePlugin : IPlugin
                {
                    public void Execute(IServiceProvider serviceProvider)
                    {
                        if (context.MessageName != "Update" || context.PrimaryEntityName != "quote") return;
                        var lines = new QueryExpression("quotedetail");
                    }

                    private void RecalculateTotals() { }
                }
            }
            """);
        File.WriteAllText(Path.Combine(repo, "AccountPreCreatePlugin.cs"), """
            namespace Acme.Plugins.Accounts
            {
                public class AccountPreCreatePlugin : IPlugin
                {
                    public void Execute(IServiceProvider serviceProvider)
                    {
                        if (context.PrimaryEntityName != "account") return;
                    }
                }
            }
            """);
        RunGit(repo, "init");
        RunGit(repo, "add", "-A");
        RunGit(repo, "-c", "user.name=T", "-c", "user.email=t@t", "commit", "-m", "plugins");

        var options = new CodeIndexOptions { Repos = [repo], WorkRoot = Path.Combine(_root, "cache") };
        _service = new CodeIndexService(
            new GitWorkTracker(options),
            new KnowledgeStore(_db, TimeProvider.System),
            new NoopJournal(),
            new NoopUsage(),
            options);
    }

    public async Task DisposeAsync()
    {
        if (_db is not null)
        {
            await _db.DisposeAsync();
        }

        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    private static void RunGit(string cwd, params string[] args)
    {
        var psi = new ProcessStartInfo("git") { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        using var p = Process.Start(psi)!;
        p.WaitForExit();
    }

    [Fact]
    public async Task Handler_search_by_entity_or_message_returns_file_and_excerpt()
    {
        var indexResult = await _service!.IndexReposAsync();
        indexResult.ClassCount.Should().Be(2);

        // Criterion: search by entity name.
        var byEntity = await _service.SearchAsync("quote");
        byEntity.IndexIsEmpty.Should().BeFalse();
        var hit = byEntity.Hits.Should().Contain(h => h.ClassName == "QuotePostUpdatePlugin").Subject;
        hit.File.Should().Be("Quotes/QuotePostUpdatePlugin.cs");
        hit.Excerpt.Should().Contain("class QuotePostUpdatePlugin");
        hit.Entities.Should().Contain(["quote", "quotedetail"]);
        hit.Messages.Should().Contain("Update");
        hit.IsPlugin.Should().BeTrue();

        // Criterion: search by message name.
        (await _service.SearchAsync("Update")).Hits
            .Should().Contain(h => h.ClassName == "QuotePostUpdatePlugin");

        // Search by another entity finds the other handler.
        (await _service.SearchAsync("account")).Hits
            .Should().Contain(h => h.ClassName == "AccountPreCreatePlugin");
    }

    [Fact]
    public async Task Un_index_VIDE_le_dit_au_lieu_de_rendre_une_liste_muette()
    {
        // #94. Une liste vide a deux causes opposées — « ce code n'existe pas » et « rien n'a jamais
        // été indexé » — et l'agent ne peut pas les distinguer. C'est la même erreur que #56, où un
        // index périmé m'a fait rédiger une cartographie fausse : la réponse était vide, assurée,
        // et sans indication de son propre état.
        // Vider explicitement la portee « code » : sans cela le test dependrait de l'ordre
        // d'execution de la classe, qui partage la meme base — une autre methode l'aurait deja
        // alimente. Un test dont le resultat depend de ses voisins ne prouve rien.
        await new KnowledgeStore(_db!, TimeProvider.System).ReplaceSnapshotAsync([], ["code"]);

        var vide = await _service!.SearchAsync("quote");

        vide.IndexIsEmpty.Should().BeTrue();
        vide.Hits.Should().BeEmpty();
        vide.Warning.Should().Contain("index_code_repos", "le refus doit porter le geste, pas seulement le constat");
    }

    [Fact]
    public async Task Un_index_ALIMENTE_qui_ne_trouve_rien_le_dit_autrement()
    {
        await _service!.IndexReposAsync();

        var rien = await _service.SearchAsync("ThisClassDoesNotExistAnywhere");

        rien.IndexIsEmpty.Should().BeFalse("l'index contient du code : l'absence porte sur le terme cherché");
        rien.Hits.Should().BeEmpty();
        rien.Warning.Should().NotBeNull();
    }

    [Fact]
    public async Task Code_index_and_metadata_snapshot_coexist_via_scoped_replace()
    {
        await _service!.IndexReposAsync();
        var store = new KnowledgeStore(_db!, TimeProvider.System);

        // A metadata reload must NOT wipe the code index (scoped replace).
        await store.ReplaceSnapshotAsync(
            [new KnowledgeComponentRecord("table", "cts_invoice", "Invoice", null, """{"logicalName":"cts_invoice"}""")],
            ["table", "solution", "form", "view", "pluginstep", "flow"]);

        (await _service.SearchAsync("quote")).Hits.Should().NotBeEmpty("the metadata snapshot must not wipe the code scope");

        // And re-indexing code must not wipe the metadata.
        await _service.IndexReposAsync();
        (await store.SearchAsync(new KnowledgeSearchQuery(Text: "cts_invoice", ComponentType: "table")))
            .Should().NotBeEmpty("the code index must not wipe the metadata scope");
    }

    /// <summary>Un dépôt client qui ne rend aucun fichier — la branche pointe à côté (#118).</summary>
    private sealed class DepotMuet : IWorkTracker
    {
        public Task<IReadOnlyList<RepositoryFile>> ReadRepositoryFilesAsync(
            string repo, string branch, IReadOnlyCollection<string> extensions, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyList<RepositoryFile>>(
                repo == "avec-du-code"
                    ? [new RepositoryFile("Plugins/Handler.cs", "namespace A { public class Handler { } }")]
                    : []);

        public Task<string> CloneOrUpdateRepoAsync(string u, string? b = null, bool d = true, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<WorkTrackerPullRequest> CreatePullRequestAsync(WorkTrackerPullRequestSpec s, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<WorkTrackerWorkItemUpdate> UpdateWorkItemAsync(WorkTrackerWorkItemSpec s, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<WorkTrackerWorkItem?> GetWorkItemAsync(string id, CancellationToken ct = default) =>
            throw new NotSupportedException();
    }

    private sealed class Depots(params SourceRepo[] repos) : ISourceRepoProvider
    {
        public IReadOnlyList<SourceRepo> GetSourceRepos() => repos;
    }

    /// <summary>Le dépôt de livraison, désigné explicitement (#120).</summary>
    private sealed class Livraison(string? repo) : IDeliveryRepoProvider
    {
        public DeliveryRepo? GetDeliveryRepo() => repo is null ? null : new DeliveryRepo(repo, "main");
    }

    private CodeIndexService ServiceAvec(ISourceRepoProvider depots, string? livraison = null) => new(
        new DepotMuet(),
        new KnowledgeStore(_db!, TimeProvider.System),
        new NoopJournal(),
        new NoopUsage(),
        new CodeIndexOptions { Repos = [], WorkRoot = Path.Combine(_root, "cache") },
        depots,
        new Livraison(livraison));

    [Fact]
    public async Task Un_depot_SANS_fichier_source_est_nomme_avec_sa_BRANCHE()
    {
        // #118, constate le 19/08 sur client4 : le tool rendait « 2 depots, 0 fichier » comme un
        // SUCCES. Un consultant qui indexe puis cherche conclut que le code du client n'existe pas,
        // alors que la branche declaree pointait peut-etre a cote. Trois etapes, aucune erreur, une
        // conclusion fausse.
        var service = ServiceAvec(new Depots(
            new SourceRepo("depot-vide", "client4/main"),
            new SourceRepo("autre-vide", "main")));

        var resultat = await service.IndexReposAsync();

        resultat.FileCount.Should().Be(0);
        resultat.Repos.Should().HaveCount(2);
        resultat.Warning.Should().NotBeNull()
            .And.Subject.Should().Contain("depot-vide").And.Contain("client4/main")
            .And.Contain("BRANCH", "c'est la cause la plus frequente, et c'est elle qu'il faut aller verifier");
    }

    [Fact]
    public async Task Une_indexation_PARTIELLE_distingue_le_depot_muet_des_autres()
    {
        // Un total n'aurait pas dit LEQUEL est muet : avec deux depots dont un seul repond, le
        // compte global reste flatteur et masque le trou.
        var service = ServiceAvec(new Depots(
            new SourceRepo("avec-du-code", "main"),
            new SourceRepo("depot-vide", "client4/main")));

        var resultat = await service.IndexReposAsync();

        resultat.FileCount.Should().Be(1);
        resultat.Repos!.Single(r => r.Repo == "avec-du-code").FileCount.Should().Be(1);
        resultat.Repos!.Single(r => r.Repo == "depot-vide").FileCount.Should().Be(0);
        resultat.Warning.Should().Contain("Partial indexing").And.Contain("depot-vide");
    }

    [Fact]
    public async Task Quand_TOUT_va_bien_il_n_y_a_AUCUN_avertissement()
    {
        // Un avertissement permanent n'est plus lu — c'est ce qui le rend utile quand il apparait.
        var service = ServiceAvec(new Depots(new SourceRepo("avec-du-code", "main")));

        var resultat = await service.IndexReposAsync();

        resultat.FileCount.Should().Be(1);
        resultat.Warning.Should().BeNull();
    }

    [Fact]
    public async Task Le_depot_de_LIVRAISON_muet_ne_declenche_AUCUN_avertissement()
    {
        // #120. Le depot de livraison recoit les pull requests de solutions, pas du C# : il est
        // normalement vide de sources. Avertir dessus produirait une alerte a CHAQUE indexation,
        // chez TOUS les clients — soit exactement l'avertissement permanent que #118 voulait eviter.
        var service = ServiceAvec(
            new Depots(
                new SourceRepo("avec-du-code", "main"),
                new SourceRepo("depot-vide", "main")),
            livraison: "depot-vide");

        var resultat = await service.IndexReposAsync();

        resultat.FileCount.Should().Be(1);
        resultat.Repos!.Single(r => r.Repo == "depot-vide").FileCount.Should().Be(0, "il est bien lu");
        resultat.Warning.Should().BeNull("le silence du depot de livraison est normal");
    }

    [Fact]
    public async Task Un_depot_de_CODE_muet_alerte_TOUJOURS_meme_a_cote_de_la_livraison()
    {
        // Le miroir : exclure la livraison ne doit pas etouffer le vrai signal.
        var service = ServiceAvec(
            new Depots(
                new SourceRepo("depot-vide", "client4/main"),
                new SourceRepo("livraison", "main")),
            livraison: "livraison");

        var resultat = await service.IndexReposAsync();

        resultat.Warning.Should().NotBeNull()
            .And.Subject.Should().Contain("depot-vide").And.NotContain("'livraison'");
    }

    [Fact]
    public async Task Quand_SEUL_le_depot_de_livraison_est_declare_l_index_vide_est_EXPLIQUE()
    {
        // Cas reel d'un client onboarde sans depot de code : l'index reste vide, et sans cette
        // phrase rien ne dirait pourquoi — le silence de la livraison etant, lui, legitime.
        var service = ServiceAvec(new Depots(new SourceRepo("livraison", "main")), livraison: "livraison");

        var resultat = await service.IndexReposAsync();

        resultat.FileCount.Should().Be(0);
        resultat.Warning.Should().NotBeNull()
            .And.Subject.Should().Contain("DELIVERY").And.Contain("Declare the client's code repository");
    }
}
