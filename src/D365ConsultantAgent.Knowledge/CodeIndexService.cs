using System.Diagnostics;
using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Jobs;

namespace D365ConsultantAgent.Knowledge;

public sealed class CodeIndexService : ICodeIndexService
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private static readonly string[] ExcludedSegments = ["bin", "obj", "packages", ".vs", "node_modules", ".git"];

    private readonly IWorkTracker _workTracker;
    private readonly IKnowledgeStore _store;
    private readonly IActionLogStore _journal;
    private readonly IUsageRecorder _usage;
    private readonly CodeIndexOptions _options;
    private readonly ISourceRepoProvider _sources;
    private readonly IDeliveryRepoProvider _delivery;

    public CodeIndexService(
        IWorkTracker workTracker,
        IKnowledgeStore store,
        IActionLogStore journal,
        IUsageRecorder usage,
        CodeIndexOptions options,
        ISourceRepoProvider? sources = null,
        IDeliveryRepoProvider? delivery = null)
    {
        _workTracker = workTracker;
        _store = store;
        _journal = journal;
        _usage = usage;
        _options = options;
        _sources = sources ?? NoSourceRepos.Instance;
        _delivery = delivery ?? NoDeliveryRepo.Instance;
    }

    /// <summary>Transforme les classes analysées d'un fichier en enregistrements de connaissance.</summary>
    private static IEnumerable<KnowledgeComponentRecord> ToRecords(
        IEnumerable<ParsedCSharpClass> parsedTypes, string repoName, string relativePath) =>
        parsedTypes.Select(parsed => new KnowledgeComponentRecord(
            "code",
            parsed.ClassName,
            parsed.Namespace is null ? parsed.ClassName : $"{parsed.Namespace}.{parsed.ClassName}",
            parsed.Entities.FirstOrDefault(),
            JsonSerializer.Serialize(new
            {
                repo = repoName,
                file = relativePath,
                @namespace = parsed.Namespace,
                className = parsed.ClassName,
                baseTypes = parsed.BaseTypes,
                methods = parsed.Methods,
                entities = parsed.Entities,
                messages = parsed.Messages,
                isPlugin = parsed.IsPlugin,
                excerpt = parsed.Excerpt,
            }, Json)));

    /// <summary>
    /// Un fichier JavaScript devient <b>un</b> enregistrement, pas un par classe : une web resource
    /// n'a pas de structure de types, elle a des references. Le nom porte le fichier, parce que
    /// c'est ce qu'un consultant ouvre.
    /// </summary>
    private static IEnumerable<KnowledgeComponentRecord> ToJavaScriptRecords(
        string content, string repoName, string relativePath)
    {
        var parsed = JavaScriptReferenceParser.Parse(content);
        var fileName = relativePath.Split('/').Last();

        yield return new KnowledgeComponentRecord(
            "code",
            fileName,
            $"{repoName}/{relativePath}",
            parsed.Tables.FirstOrDefault(),
            JsonSerializer.Serialize(new
            {
                repo = repoName,
                file = relativePath,
                @namespace = (string?)null,
                className = fileName,
                baseTypes = Array.Empty<string>(),
                methods = parsed.Functions,
                entities = parsed.Tables,
                // Les colonnes citees sont ce qui repond a « quel script touche cette colonne ? ».
                columns = parsed.Columns,
                messages = Array.Empty<string>(),
                isPlugin = false,
                language = "javascript",
                excerpt = content.Length <= 400 ? content : content[..400],
            }, Json));
    }

    public async Task<CodeIndexResult> IndexReposAsync(CancellationToken cancellationToken = default)
    {
        // F-707 : les dépôts à indexer sont ceux **du client**, déclarés dans sa connexion Azure
        // DevOps. Ils venaient de `D365ConsultantAgent:CodeIndex:Repos`, une configuration d'HÔTE : sur une
        // instance multi-client, tout le monde voyait donc les dépôts du serveur et jamais les
        // siens. La configuration d'hôte reste en repli pour le mono-client historique.
        var sources = _sources.GetSourceRepos();
        if (sources.Count == 0 && _options.Repos.Length == 0)
        {
            throw new InvalidOperationException(
                "No source repository is declared for this client: set them in the console "
                + "(client record → Azure DevOps → source repositories).");
        }

        var stopwatch = Stopwatch.StartNew();
        var records = new List<KnowledgeComponentRecord>();
        var fileCount = 0;
        var repoCount = 0;
        var parDepot = new List<IndexedRepo>();

        foreach (var source in sources)
        {
            repoCount++;
            var avantFichiers = fileCount;
            var avantRecords = records.Count;
            // Lecture par API REST : aucune copie de travail, donc ni disque ni identifiant git sur
            // le serveur hébergé — et rien à isoler entre clients puisque rien n'est écrit.
            // #58 : le JavaScript est indexe aussi. Il ne passe PAS par le parseur C# — lui donner du
            // JS produirait des enregistrements faux plutot qu'une erreur, exactement le silence qui
            // rend un index perime dangereux (#56). Chaque langage a son extracteur.
            var files = await _workTracker.ReadRepositoryFilesAsync(
                source.Repo, source.Branch, [".cs", ".js"], cancellationToken);

            foreach (var file in files)
            {
                fileCount++;
                records.AddRange(file.Path.EndsWith(".js", StringComparison.OrdinalIgnoreCase)
                    ? ToJavaScriptRecords(file.Content, source.Repo, file.Path)
                    : ToRecords(CSharpCodeParser.Parse(file.Content), source.Repo, file.Path));
            }

            // Le detail par depot, et pas seulement un total : un total de zero sur deux depots ne
            // dit pas LEQUEL est muet, ni sur quelle branche on a regarde.
            parDepot.Add(new IndexedRepo(
                source.Repo, source.Branch, fileCount - avantFichiers, records.Count - avantRecords));
        }

        // Repli mono-client : dépôts d'hôte clonés à l'ancienne, **seulement** si le client n'en
        // déclare aucun. Un client qui a déclaré ses dépôts ne doit jamais voir ceux du serveur.
        if (sources.Count == 0)
        {
            foreach (var repoUrl in _options.Repos)
            {
                repoCount++;
                var avantFichiers = fileCount;
                var avantRecords = records.Count;

                var localPath = await _workTracker.CloneOrUpdateRepoAsync(repoUrl, null, cancellationToken: cancellationToken);
                var repoName = repoUrl.TrimEnd('/').Split('/').Last();

                foreach (var file in EnumerateCSharpFiles(localPath))
                {
                    fileCount++;
                    var relativePath = Path.GetRelativePath(localPath, file).Replace('\\', '/');
                    var content = await File.ReadAllTextAsync(file, cancellationToken);
                    records.AddRange(ToRecords(CSharpCodeParser.Parse(content), repoName, relativePath));
                }

                // Le repli mono-client rend le meme detail : un chemin d'hote muet trompe autant
                // qu'un depot client muet, et se diagnostique de la meme facon.
                parDepot.Add(new IndexedRepo(
                    repoName, "(chemin d'hôte)", fileCount - avantFichiers, records.Count - avantRecords));
            }
        }

        await _store.ReplaceSnapshotAsync(records, ["code"], cancellationToken);

        stopwatch.Stop();
        var result = new CodeIndexResult(
            repoCount, fileCount, records.Count, Math.Round(stopwatch.Elapsed.TotalSeconds, 1),
            parDepot.Count == 0 ? null : parDepot,
            Avertissement(parDepot, fileCount, _delivery.GetDeliveryRepo()?.Repo));

        await _journal.AppendAsync(new ActionLogEntry
        {
            RunId = Guid.Empty,
            WorkItemId = "system",
            ToolName = "index_code_repos",
            Outcome = ActionOutcome.Success,
            PayloadJson = JsonSerializer.Serialize(result),
        }, cancellationToken);
        await _usage.RecordAsync(
            UsageKind.JobMinutes, Math.Max(1, (decimal)Math.Ceiling(stopwatch.Elapsed.TotalMinutes)), "minute",
            null, "system", """{"tool":"index_code_repos"}""", cancellationToken);

        return result;
    }

    /// <summary>
    /// Dit ce qui, dans le résultat, peut tromper — et rien d'autre (#118).
    ///
    /// <para>Un dépôt parcouru sans qu'aucun fichier source en sorte est presque toujours une
    /// <b>branche</b> mal désignée dans la fiche client, pas un client sans code. Le taire produit un
    /// index vide annoncé comme un succès, puis une recherche qui rend zéro résultat, puis la
    /// conclusion que le code n'existe pas. Trois étapes, aucune erreur, une conclusion fausse.</para>
    ///
    /// <para>L'avertissement reste <c>null</c> quand tout va bien : un avertissement permanent
    /// n'est plus lu.</para>
    ///
    /// <para><b>Le dépôt de LIVRAISON en est exclu (#120).</b> Il est souvent déclaré parmi les
    /// dépôts à indexer, et il ne contient légitimement aucune source — il reçoit les pull requests
    /// de solutions, pas du C#. Avertir dessus produirait une alerte à <b>chaque</b> indexation, chez
    /// <b>tous</b> les clients : exactement ce que cette méthode existe pour éviter. On le reconnaît
    /// sans le deviner, par le même signal explicite qui sert à choisir le dépôt des plugins (#83).</para>
    /// </summary>
    private static string? Avertissement(
        IReadOnlyList<IndexedRepo> parDepot, int fileCount, string? deliveryRepo)
    {
        if (parDepot.Count == 0)
        {
            return null;
        }

        var muets = parDepot
            .Where(r => r.FileCount == 0
                && !string.Equals(r.Repo, deliveryRepo, StringComparison.OrdinalIgnoreCase))
            .ToList();

        if (muets.Count == 0)
        {
            // Rien à signaler... sauf si l'index est vide parce que le SEUL dépôt déclaré est celui
            // de livraison. Le taire laisserait un index vide sans explication, alors que la cause
            // est nette et la correction simple.
            return fileCount == 0 && parDepot.Count > 0
                ? "The index is EMPTY: the only declared repository is the DELIVERY one "
                    + $"('{deliveryRepo}'), which receives solution pull requests and holds no source "
                    + "code. Declare the client's code repository in the console "
                    + "(client record → Azure DevOps → source repositories)."
                : null;
        }

        var liste = string.Join(", ", muets.Select(r => $"'{r.Repo}' (branch '{r.Branch}')"));

        return fileCount == 0
            ? $"NO source file (.cs/.js) was found: {liste}. The index is therefore EMPTY, and a "
                + "search will find nothing in it — which does not prove that this code does not exist. "
                + "Check the BRANCH declared in the client record first: it is the most frequent cause, "
                + "and a repository answers normally even when the branch points elsewhere."
            : $"Partial indexing: no source file in {liste}. The other repositories were indexed. "
                + "Check the branch declared for this one before concluding it holds no code.";
    }

    public async Task<CodeSearchResult> SearchAsync(
        string text, int maxResults = 10, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        var hits = await _store.SearchAsync(
            new KnowledgeSearchQuery(text, "code", null, Math.Clamp(maxResults, 1, 50)), cancellationToken);

        var results = new List<CodeSearchHit>();
        foreach (var hit in hits)
        {
            var payload = await _store.GetComponentDefinitionAsync("code", hit.Name, hit.ParentTable, cancellationToken);
            if (payload is null)
            {
                continue;
            }

            using var document = JsonDocument.Parse(payload);
            var root = document.RootElement;
            results.Add(new CodeSearchHit(
                root.GetProperty("className").GetString() ?? hit.Name,
                root.TryGetProperty("namespace", out var ns) ? ns.GetString() : null,
                root.GetProperty("repo").GetString() ?? string.Empty,
                root.GetProperty("file").GetString() ?? string.Empty,
                root.TryGetProperty("isPlugin", out var p) && p.GetBoolean(),
                ReadArray(root, "entities"),
                ReadArray(root, "messages"),
                ReadArray(root, "methods"),
                root.TryGetProperty("excerpt", out var e) ? e.GetString() ?? string.Empty : string.Empty));
        }

        if (results.Count > 0)
        {
            return new CodeSearchResult(false, results);
        }

        // Zero resultat : il reste a savoir POURQUOI. Une sonde sans texte distingue « l'index est
        // vide » de « rien ne correspond » — deux reponses identiques a l'ecran, deux conclusions
        // opposees pour l'agent (#94).
        var sonde = await _store.SearchAsync(new KnowledgeSearchQuery(null, "code", null, 1), cancellationToken);
        return sonde.Count == 0
            ? new CodeSearchResult(true, [],
                "The code index is EMPTY: no repository has been indexed for this client yet. "
                + "An absence of results therefore proves nothing — run index_code_repos, then search "
                + "again before concluding that this code does not exist.")
            : new CodeSearchResult(false, [],
                "No result, but the index does hold code: either the term is not in it, or the "
                + "index predates the repository's latest change. Run index_code_repos again if the "
                + "repository has moved since.");
    }

    private static IReadOnlyList<string> ReadArray(JsonElement root, string property) =>
        root.TryGetProperty(property, out var array) && array.ValueKind == JsonValueKind.Array
            ? array.EnumerateArray().Select(e => e.GetString()).Where(s => s is not null).Cast<string>().ToList()
            : [];

    private static IEnumerable<string> EnumerateCSharpFiles(string root) =>
        Directory.EnumerateFiles(root, "*.cs", SearchOption.AllDirectories)
            .Where(f => !f.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                .Any(segment => ExcludedSegments.Contains(segment, StringComparer.OrdinalIgnoreCase)));
}
