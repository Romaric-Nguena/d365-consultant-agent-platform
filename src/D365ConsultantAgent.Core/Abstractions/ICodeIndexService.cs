namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>Ce qu'un dépôt a réellement livré à l'indexation (#118).</summary>
/// <param name="FileCount">
/// Fichiers <c>.cs</c>/<c>.js</c> trouvés sur cette branche. <b>Zéro n'est pas un détail</b> : c'est
/// la différence entre « ce client n'a pas de code » et « je regarde la mauvaise branche ».
/// </param>
public sealed record IndexedRepo(string Repo, string Branch, int FileCount, int RecordCount);

/// <summary>
/// Ce qu'une indexation a produit — <b>dépôt par dépôt</b>, et non un total (#118).
///
/// <para><b>Le défaut corrigé.</b> Constaté le 19/08/2026 : sur <c>client4</c>, le tool rendait
/// <c>repoCount 2, fileCount 0</c> et présentait cela comme un <b>succès</b>. Un consultant qui
/// indexe puis cherche conclut alors que le code du client n'existe pas — alors que la branche
/// interrogée était peut-être simplement la mauvaise. C'est la forme de défaut qui revient le plus
/// dans ce produit : une réponse vraie qui laisse conclure faux.</para>
/// </summary>
/// <param name="Warning">
/// Renseigné <b>uniquement</b> quand le résultat peut tromper — aucun fichier nulle part, ou un
/// dépôt muet parmi d'autres. <c>null</c> quand tout s'est passé normalement, pour qu'un
/// avertissement garde son poids.
/// </param>
public sealed record CodeIndexResult(
    int RepoCount,
    int FileCount,
    int ClassCount,
    double DurationSeconds,
    IReadOnlyList<IndexedRepo>? Repos = null,
    string? Warning = null);

/// <summary>
/// Ce que rend une recherche de code : les resultats, et **l'etat de l'index** (#94).
///
/// <para><b>Pourquoi l'etat compte autant que les resultats.</b> Une liste vide a deux causes
/// opposees : le code cherche n'existe pas, ou l'index n'a jamais ete alimente. Sans distinction,
/// un agent conclut « ce plugin n'existe pas » d'un index vide — la meme erreur exactement que #56,
/// ou j'ai redige une cartographie fausse a partir d'un index perime qui repondait avec assurance.
/// `search_metadata_index` porte sa fraicheur depuis ce jour-la ; `search_code_index`, non.</para>
/// </summary>
/// <param name="Warning">Renseigne uniquement quand la reponse peut tromper. <c>null</c> sinon.</param>
public sealed record CodeSearchResult(
    bool IndexIsEmpty,
    IReadOnlyList<CodeSearchHit> Hits,
    string? Warning = null);

/// <summary>One code search hit: the handler class with its file and excerpt.</summary>
public sealed record CodeSearchHit(
    string ClassName,
    string? Namespace,
    string Repo,
    string File,
    bool IsPlugin,
    IReadOnlyList<string> Entities,
    IReadOnlyList<string> Messages,
    IReadOnlyList<string> Methods,
    string Excerpt);

/// <summary>
/// Plugin code index (cadrage §7.3): clones the configured repos, indexes C# classes and
/// methods with plugin heuristics (entities, messages), loads the knowledge base (scope
/// "code") and answers handler searches by entity/message name with file + excerpt.
/// </summary>
public interface ICodeIndexService
{
    Task<CodeIndexResult> IndexReposAsync(CancellationToken cancellationToken = default);

    Task<CodeSearchResult> SearchAsync(string text, int maxResults = 10, CancellationToken cancellationToken = default);
}
