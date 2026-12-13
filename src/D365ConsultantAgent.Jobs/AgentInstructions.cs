namespace D365ConsultantAgent.Jobs;

/// <summary>
/// Dépose les instructions d'agent D365ConsultantAgent dans la copie de travail du consultant — <b>sans</b>
/// les verser dans le dépôt du client.
///
/// <para><b>Le besoin.</b> GitHub Copilot ne lit ses instructions que dans le dépôt ouvert :
/// <c>.github/copilot-instructions.md</c> et <c>.github/prompts/*.prompt.md</c>. Sans elles, le
/// consultant doit deviner quel tool appeler et dans quel ordre — c'est le défaut #88.</para>
///
/// <para><b>Pourquoi ne pas simplement les commiter.</b> Ce dépôt appartient au client. Y verser
/// notre méthode de travail la lui livre — une ESN qui reprendrait la TMA hériterait de notre mode
/// d'emploi — et créerait autant de copies divergentes que de clients, à re-synchroniser à chaque
/// évolution. On les écrit donc <b>localement</b>, et on les sort du suivi git par
/// <c>.git/info/exclude</c>, qui est propre au poste et ne modifie même pas le <c>.gitignore</c>
/// versionné du client.</para>
///
/// <para><b>Ce qui appartient au client reste au client.</b> Un fichier déjà présent qui ne porte
/// pas notre marque n'est jamais écrasé : c'est le sien, et le remplacer par le nôtre serait une
/// perte de travail déguisée en mise à jour.</para>
/// </summary>
public static class AgentInstructions
{
    /// <summary>Notre marque, en première ligne : c'est elle qui autorise la réécriture.</summary>
    public const string Marque = "<!-- D365ConsultantAgent — fichier géré par l'outil, non versionné. -->";

    private static readonly string[] Exclusions =
    [
        "/.github/copilot-instructions.md",
        "/.github/prompts/d365agent-*.prompt.md",
        "/.github/agents/d365agent-*.md",
        "/.github/chatmodes/d365agent-*.md",
    ];

    /// <summary>
    /// Écrit (ou rafraîchit) les instructions dans <paramref name="repoPath"/> depuis le jeu livré
    /// avec le runner, et garantit leur exclusion locale. Rend les chemins relatifs déposés.
    ///
    /// <para>Aucune de ces étapes n'est un prérequis au travail : un échec est silencieux, parce
    /// qu'un ticket ne doit pas s'arrêter faute d'un fichier de confort.</para>
    /// </summary>
    public static async Task<IReadOnlyList<string>> DeployAsync(
        string repoPath, string? sourceDirectory = null, CancellationToken cancellationToken = default)
    {
        var source = sourceDirectory ?? Path.Combine(AppContext.BaseDirectory, "templates", "agent");
        if (!Directory.Exists(source) || !Directory.Exists(Path.Combine(repoPath, ".git")))
        {
            return [];
        }

        var deposes = new List<string>();
        foreach (var fichier in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var relatif = Path.GetRelativePath(source, fichier).Replace('\\', '/');
            var cible = Path.Combine(repoPath, ".github", relatif.Replace('/', Path.DirectorySeparatorChar));

            if (File.Exists(cible) && !await EstANousAsync(cible, cancellationToken))
            {
                // Le client a le sien : il gagne, et on ne le dit qu'au journal.
                continue;
            }

            Directory.CreateDirectory(Path.GetDirectoryName(cible)!);
            var contenu = await File.ReadAllTextAsync(fichier, cancellationToken);
            await File.WriteAllTextAsync(cible, $"{Marque}\n\n{contenu}", cancellationToken);
            deposes.Add($".github/{relatif}");
        }

        if (deposes.Count > 0)
        {
            await EnsureExcludeAsync(repoPath, cancellationToken);
        }

        return deposes;
    }

    private static async Task<bool> EstANousAsync(string chemin, CancellationToken cancellationToken)
    {
        try
        {
            using var lecteur = new StreamReader(chemin);
            var premiere = await lecteur.ReadLineAsync(cancellationToken);
            return premiere?.Contains("D365ConsultantAgent", StringComparison.Ordinal) == true
                && premiere.StartsWith("<!--", StringComparison.Ordinal);
        }
        catch (IOException)
        {
            // Illisible : on le traite comme celui du client, donc on n'y touche pas.
            return false;
        }
    }

    /// <summary>
    /// Ajoute nos motifs à <c>.git/info/exclude</c>, une fois. Ce fichier est local au poste : le
    /// <c>.gitignore</c> du client, lui, est versionné — le modifier serait déjà écrire chez lui.
    /// </summary>
    private static async Task EnsureExcludeAsync(string repoPath, CancellationToken cancellationToken)
    {
        try
        {
            var dossier = Path.Combine(repoPath, ".git", "info");
            Directory.CreateDirectory(dossier);
            var chemin = Path.Combine(dossier, "exclude");
            var existant = File.Exists(chemin) ? await File.ReadAllTextAsync(chemin, cancellationToken) : string.Empty;

            var manquants = Exclusions.Where(m => !existant.Contains(m, StringComparison.Ordinal)).ToList();
            if (manquants.Count == 0)
            {
                return;
            }

            var ajout = existant.Length > 0 && !existant.EndsWith('\n') ? "\n" : string.Empty;
            await File.AppendAllTextAsync(
                chemin,
                $"{ajout}\n# Instructions d'agent D365ConsultantAgent : deposees par l'outil, jamais versionnees.\n"
                + string.Join('\n', manquants) + "\n",
                cancellationToken);
        }
        catch (IOException)
        {
            // Sans exclusion, les fichiers apparaissent en « non suivis » : genant, pas bloquant.
        }
    }
}
