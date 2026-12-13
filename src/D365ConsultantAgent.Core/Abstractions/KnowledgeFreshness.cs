namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>
/// Âge de la base de connaissance, joint à <b>chaque</b> réponse de lecture (#56).
///
/// <para><b>Le défaut corrigé.</b> Le 30/07/2026, en jouant le ticket d'analyse T6,
/// <c>search_metadata_index</c> a déclaré qu'une table n'existait pas — alors qu'elle était créée,
/// livrée et fusionnée depuis deux jours. L'index n'avait pas été rafraîchi, et <b>rien ne le
/// disait</b> : une liste vide est indiscernable d'une absence réelle. J'ai moi-même rédigé une
/// cartographie fausse avant de me recouper avec un tool de lecture directe.</para>
///
/// <para><b>Pourquoi la date seule ne suffit pas.</b> Un agent lit une réponse, pas des métadonnées.
/// Tant que la péremption n'est qu'un champ parmi d'autres, elle passe inaperçue ; d'où
/// <see cref="Warning"/>, une phrase en clair qui dit quoi faire. C'est la différence entre
/// « informer » et « avertir ».</para>
/// </summary>
public sealed record KnowledgeFreshness(
    DateTime? TakenAtUtc,
    int ComponentCount,
    double? AgeHours,
    string Status,
    string? Warning)
{
    public const string Fresh = "fresh";
    public const string Stale = "stale";
    public const string Never = "never";

    /// <summary>
    /// Seuil par défaut, en heures. Une journée de TMA : au-delà, l'environnement a probablement
    /// bougé — souvent du fait de D365ConsultantAgent lui-même, dont les écritures ne rafraîchissent pas
    /// l'index.
    /// </summary>
    public const double DefaultStaleAfterHours = 24;

    /// <param name="writeToolSince">
    /// Nom du dernier tool d'écriture ayant réussi <b>depuis</b> l'instantané, s'il y en a un. C'est
    /// le signal <b>certain</b> : l'âge ne fait que présumer la péremption, une écriture postérieure
    /// la prouve — et c'est D365ConsultantAgent lui-même qui l'a causée. Le cas exact du 30/07 : l'index datait
    /// d'avant la livraison de T2, qui avait créé la table qu'il déclarait inexistante.
    /// </param>
    public static KnowledgeFreshness Describe(
        KnowledgeSnapshotInfo? snapshot, DateTime utcNow,
        double staleAfterHours = DefaultStaleAfterHours, string? writeToolSince = null)
    {
        if (snapshot is null)
        {
            return new KnowledgeFreshness(null, 0, null, Never,
                "The knowledge base has never been populated: run run_metadata_snapshot. "
                + "While it is empty, an absence of results proves nothing.");
        }

        var age = Math.Round((utcNow - snapshot.TakenAtUtc).TotalHours, 1);

        // Une écriture postérieure l'emporte sur l'âge, quel qu'il soit : un index de dix minutes
        // est déjà faux si une colonne a été créée entre-temps.
        if (!string.IsNullOrWhiteSpace(writeToolSince))
        {
            return new KnowledgeFreshness(snapshot.TakenAtUtc, snapshot.ComponentCount, age, Stale,
                $"D365ConsultantAgent changed this environment since the last snapshot ({writeToolSince}). "
                + "The index therefore does NOT carry that change, and an empty answer proves nothing. "
                + "Run run_metadata_snapshot before concluding.");
        }

        if (age < staleAfterHours)
        {
            return new KnowledgeFreshness(snapshot.TakenAtUtc, snapshot.ComponentCount, age, Fresh, null);
        }

        return new KnowledgeFreshness(snapshot.TakenAtUtc, snapshot.ComponentCount, age, Stale,
            $"Index is {age:0.#} h old (last snapshot on {snapshot.TakenAtUtc:yyyy-MM-dd HH:mm} UTC). "
            + "A component created since is not in it, so an empty answer does NOT prove its absence. "
            + "Run run_metadata_snapshot before concluding.");
    }
}
