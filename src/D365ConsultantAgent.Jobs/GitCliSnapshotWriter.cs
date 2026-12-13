namespace D365ConsultantAgent.Jobs;

/// <summary>Result of a snapshot commit. CommitId is null when nothing changed.</summary>
public sealed record GitCommitResult(string? CommitId, bool Changed);

/// <summary>Commits snapshot folders into the customizations repo. Seam for tests.</summary>
public interface IGitSnapshotWriter
{
    Task<GitCommitResult> CommitAsync(string repoPath, string relativePath, string message, CancellationToken cancellationToken = default);

    /// <summary>Creates or resets the branch at the current HEAD and checks it out (F-301: fix/&lt;WI&gt;).</summary>
    Task CheckoutBranchAsync(string repoPath, string branch, CancellationToken cancellationToken = default);

    /// <summary>
    /// Se place sur la branche d'un ticket : <b>reprend</b> celle du distant si elle existe, la crée
    /// depuis l'état courant sinon.
    ///
    /// <para>Différence essentielle avec <see cref="CheckoutBranchAsync"/>, qui recale la branche
    /// sur HEAD : ici, la branche peut déjà porter du travail — le scaffold d'une étape précédente,
    /// ou des commits qu'un consultant vient de pousser depuis Visual Studio. Les écraser
    /// reviendrait à perdre du travail publié pour avoir voulu repartir propre.</para>
    /// </summary>
    Task CheckoutTicketBranchAsync(string repoPath, string branch, CancellationToken cancellationToken = default);

    /// <summary>
    /// Pousse la branche vers <c>origin</c> avec les identifiants <b>du poste</b>.
    ///
    /// <para>Rend le motif d'échec plutôt que de lever : le commit, lui, a réussi, et le perdre
    /// pour un problème de réseau ou de droits serait payer trop cher. L'appelant le signale.</para>
    /// </summary>
    Task<string?> TryPushAsync(string repoPath, string branch, CancellationToken cancellationToken = default);

    /// <summary>
    /// Commite <b>exactement</b> les chemins donnés, et rien d'autre.
    ///
    /// <para><b>Pourquoi ce n'est pas un détail.</b> Depuis que la copie de travail peut être celle
    /// du consultant — celle qu'il a ouverte dans son IDE —, un <c>git add</c> sur tout le dépôt
    /// emporterait <b>son travail en cours</b> dans le commit de l'agent. Un développeur qui voit
    /// ses modifications à moitié finies partir dans une pull request cesse, à juste titre, de faire
    /// confiance à l'outil.</para>
    ///
    /// <para>Implémentation par défaut : le comportement historique (tout le dépôt). Elle existe pour
    /// les doublures de test, pas pour la production.</para>
    /// </summary>
    Task<GitCommitResult> CommitPathsAsync(
        string repoPath, IReadOnlyList<string> paths, string message, CancellationToken cancellationToken = default)
        => CommitAsync(repoPath, ".", message, cancellationToken);

    /// <summary>
    /// Ce qui reste modifié dans la copie de travail — donc ce que l'agent a <b>laissé de côté</b>.
    /// Le dire est ce qui rend le commit ciblé lisible : sans cela, le consultant ne sait pas si son
    /// travail a été pris, ignoré, ou perdu.
    /// </summary>
    Task<IReadOnlyList<string>> ListPendingChangesAsync(
        string repoPath, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<string>>([]);

    /// <summary>
    /// Le contenu d'un fichier <b>tel qu'il était</b> à un commit donné, ou <c>null</c> s'il n'y
    /// existait pas. Sert à reconnaître une régression (#99) : un fichier qui revient exactement
    /// sous une version déjà commitée par le run en cours n'est presque jamais voulu.
    /// </summary>
    Task<string?> ReadFileAtCommitAsync(
        string repoPath, string commitId, string relativePath, CancellationToken cancellationToken = default)
        => Task.FromResult<string?>(null);
}

/// <summary>git CLI implementation with a fixed committer identity (no reliance on machine config).</summary>
public sealed class GitCliSnapshotWriter : IGitSnapshotWriter
{
    public async Task<GitCommitResult> CommitAsync(
        string repoPath, string relativePath, string message, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(Path.Combine(repoPath, ".git")))
        {
            throw new InvalidOperationException(
                $"'{repoPath}' is not a git repository (D365ConsultantAgent:Snapshots:RepoPath must point to a working copy).");
        }

        // Les sorties de compilation sont tenues à l'écart par le `.gitignore` du dépôt, pas ici.
        //
        // Première tentative le 03/08/2026 : des exclusions de chemin sur ce `git add`. MESURÉ, et
        // faux — `git add -A -- <sous-chemin> :(exclude)**/bin/**` ne met **rien** en index, les
        // motifs d'exclusion étant ancrés à la racine alors que le chemin positif restreint la
        // portée. La suite de tests l'a attrapé ; sans elle, les snapshots de solution auraient
        // cessé de commiter quoi que ce soit, en silence.
        await RunGitAsync(repoPath, ["add", "-A", "--", relativePath], cancellationToken);

        var (statusExit, status) = await ProcessRunner.RunAsync(
            "git", ["status", "--porcelain", "--", relativePath], repoPath, TimeSpan.FromMinutes(1), cancellationToken);
        if (statusExit != 0)
        {
            throw new InvalidOperationException($"git status failed: {status}");
        }

        if (string.IsNullOrWhiteSpace(status))
        {
            return new GitCommitResult(null, false);
        }

        await RunGitAsync(
            repoPath,
            ["-c", "user.name=D365ConsultantAgent", "-c", "user.email=d365agent@noreply.local", "commit", "-m", message,
             "--", relativePath],
            cancellationToken);

        var (_, head) = await ProcessRunner.RunAsync(
            "git", ["rev-parse", "HEAD"], repoPath, TimeSpan.FromMinutes(1), cancellationToken);
        return new GitCommitResult(head.Trim(), true);
    }

    public Task CheckoutBranchAsync(string repoPath, string branch, CancellationToken cancellationToken = default)
    {
        if (!Directory.Exists(Path.Combine(repoPath, ".git")))
        {
            throw new InvalidOperationException(
                $"'{repoPath}' is not a git repository (D365ConsultantAgent:Snapshots:RepoPath must point to a working copy).");
        }

        return RunGitAsync(repoPath, ["checkout", "-B", branch], cancellationToken);
    }

    public async Task CheckoutTicketBranchAsync(string repoPath, string branch, CancellationToken cancellationToken = default)
    {
        // Trois situations, trois gestes differents. `checkout -B` reussit dans les trois, mais en
        // ecrasant dans deux d'entre elles — c'est precisement ce qu'on cherche a ne plus faire.
        var locale = await ExistsAsync(repoPath, $"refs/heads/{branch}", cancellationToken);
        var distante = await ExistsAsync(repoPath, $"refs/remotes/origin/{branch}", cancellationToken);

        if (!locale)
        {
            // Rien en local : on part du distant s'il existe, de l'etat courant sinon.
            await CheckoutAsync(
                repoPath,
                distante ? ["checkout", "-b", branch, $"origin/{branch}"] : ["checkout", "-b", branch],
                cancellationToken);
            return;
        }

        await CheckoutAsync(repoPath, ["checkout", branch], cancellationToken);

        if (!distante)
        {
            return;
        }

        // La copie est peut-etre en retard : un consultant a pu pousser depuis Visual Studio entre
        // deux appels, et compiler sans ses commits rendrait une assembly silencieusement perimee.
        //
        // `--ff-only` est ce qui rend ce rattrapage sur : il avance quand c'est sans ambiguite, et
        // ECHOUE des que la copie porte du travail que le distant n'a pas — typiquement un
        // `commit_files` dont la poussee n'a pas abouti. On laisse alors la copie telle quelle :
        // un build en retard se voit, un commit efface ne se retrouve pas.
        try
        {
            await RunGitAsync(repoPath, ["merge", "--ff-only", $"origin/{branch}"], cancellationToken);
        }
        catch (InvalidOperationException)
        {
        }
    }

    /// <summary>
    /// Exécute un changement de branche, en écartant les <b>sorties de compilation</b> qui le
    /// bloqueraient — et seulement elles.
    ///
    /// <para>Vaut pour les deux gestes : reprendre une branche locale, et en créer une depuis le
    /// distant. Le premier correctif ne couvrait que la reprise, et l'échec est revenu tel quel sur
    /// la création — la branche d'un ticket neuf, c'est-à-dire le cas le plus fréquent.</para>
    ///
    /// <para><b>Pourquoi c'est nécessaire.</b> Une copie de travail qui compile a toujours des
    /// <c>bin/</c> et <c>obj/</c> modifiés. Tant qu'ils étaient suivis par git (avant #69), changer
    /// de branche échouait : « Your local changes would be overwritten by checkout ». Constaté le
    /// 03/08/2026 en reprenant une branche poussée depuis le poste d'un consultant.</para>
    ///
    /// <para><b>Pourquoi c'est étroit, et doit le rester.</b> On n'écarte que ce qui est sous
    /// <c>bin/</c> ou <c>obj/</c> : ces fichiers sont régénérés par la compilation suivante, les
    /// jeter ne perd rien. Dès qu'un fichier de <b>code</b> fait obstacle, on échoue — c'est
    /// exactement la garantie de #65, et l'assouplir ici la reprendrait d'une main ce qu'elle a
    /// donné de l'autre.</para>
    /// </summary>
    private static async Task CheckoutAsync(
        string repoPath, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        try
        {
            await RunGitAsync(repoPath, arguments, cancellationToken);
            return;
        }
        catch (InvalidOperationException ex)
        {
            var obstacles = SortiesDeCompilationBloquantes(ex.Message);
            if (obstacles.Count == 0)
            {
                throw;
            }

            // On les SUPPRIME, plutôt que de les restaurer depuis git : la branche courante ne les
            // connaît pas forcément (`checkout -- <chemin>` échouerait alors), et surtout c'est ce
            // qu'on veut dire — une sortie de compilation se jette, la branche cible fournira la
            // sienne et la compilation suivante la régénérera.
            foreach (var obstacle in obstacles)
            {
                var chemin = Path.Combine(repoPath, obstacle.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(chemin))
                {
                    File.Delete(chemin);
                }
            }

            await RunGitAsync(repoPath, arguments, cancellationToken);
        }
    }

    /// <summary>
    /// Les chemins que git nomme comme obstacles, filtrés aux seules sorties de compilation.
    ///
    /// <para>Rend une liste <b>vide</b> dès qu'un obstacle n'en est pas une : mieux vaut échouer que
    /// jeter le travail de quelqu'un pour faire passer un changement de branche.</para>
    /// </summary>
    private static List<string> SortiesDeCompilationBloquantes(string message)
    {
        if (!message.Contains("would be overwritten by checkout", StringComparison.Ordinal))
        {
            return [];
        }

        var chemins = new List<string>();
        foreach (var ligne in message.Split('\n'))
        {
            var chemin = ligne.Trim();
            if (chemin.Length == 0 || chemin.EndsWith(':') || chemin.StartsWith("error", StringComparison.OrdinalIgnoreCase)
                || chemin.StartsWith("Please", StringComparison.OrdinalIgnoreCase)
                || chemin.StartsWith("Aborting", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!chemin.Contains("/bin/", StringComparison.Ordinal) && !chemin.Contains("/obj/", StringComparison.Ordinal)
                && !chemin.StartsWith("bin/", StringComparison.Ordinal) && !chemin.StartsWith("obj/", StringComparison.Ordinal))
            {
                // Un fichier de code fait obstacle : on ne touche à rien.
                return [];
            }

            chemins.Add(chemin);
        }

        return chemins;
    }

    private static async Task<bool> ExistsAsync(string repoPath, string reference, CancellationToken cancellationToken)
    {
        var (exitCode, _) = await ProcessRunner.RunAsync(
            "git", ["rev-parse", "--verify", reference], repoPath, TimeSpan.FromMinutes(1), cancellationToken);
        return exitCode == 0;
    }

    public async Task<GitCommitResult> CommitPathsAsync(
        string repoPath, IReadOnlyList<string> paths, string message, CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0)
        {
            return new GitCommitResult(null, false);
        }

        // `git add --` suivi des chemins EXACTS : ce qui n'est pas nommé n'est pas mis en index,
        // donc le travail en cours du consultant reste intact dans sa copie.
        await RunGitAsync(repoPath, ["add", "--", .. paths], cancellationToken);

        var (statusExit, status) = await ProcessRunner.RunAsync(
            "git", ["diff", "--cached", "--name-only"], repoPath, TimeSpan.FromMinutes(1), cancellationToken);
        if (statusExit != 0)
        {
            throw new InvalidOperationException($"git diff --cached failed: {status}");
        }

        if (string.IsNullOrWhiteSpace(status))
        {
            return new GitCommitResult(null, false);
        }

        await RunGitAsync(repoPath, ["commit", "-m", message], cancellationToken);
        var (_, sha) = await ProcessRunner.RunAsync(
            "git", ["rev-parse", "HEAD"], repoPath, TimeSpan.FromMinutes(1), cancellationToken);

        return new GitCommitResult(sha.Trim(), true);
    }

    public async Task<IReadOnlyList<string>> ListPendingChangesAsync(
        string repoPath, CancellationToken cancellationToken = default)
    {
        var (exitCode, output) = await ProcessRunner.RunAsync(
            "git", ["status", "--porcelain"], repoPath, TimeSpan.FromMinutes(1), cancellationToken);

        return exitCode != 0
            ? []
            : output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(l => l.Length > 3 ? l[3..].Trim() : l.Trim())
                .Where(l => l.Length > 0)
                .ToList();
    }

    public async Task<string?> ReadFileAtCommitAsync(
        string repoPath, string commitId, string relativePath, CancellationToken cancellationToken = default)
    {
        // `git show <commit>:<chemin>` veut des séparateurs POSIX, y compris sous Windows.
        var (exitCode, output) = await ProcessRunner.RunAsync(
            "git", ["show", $"{commitId}:{relativePath.Replace('\\', '/')}"], repoPath,
            TimeSpan.FromMinutes(1), cancellationToken);

        // Fichier absent à ce commit : ce n'est pas une panne, c'est une réponse.
        return exitCode == 0 ? output : null;
    }

    public async Task<string?> TryPushAsync(string repoPath, string branch, CancellationToken cancellationToken = default)
    {
        // Aucun jeton injecté ici : c'est le gestionnaire d'identifiants du poste qui authentifie,
        // donc **le consultant**. Le commit poussé porte alors son identité dans l'historique du
        // client — ce qu'un PAT de service effacerait, en attribuant tout le travail à une machine.
        var (exitCode, output) = await ProcessRunner.RunAsync(
            "git", ["push", "--set-upstream", "origin", branch], repoPath,
            TimeSpan.FromMinutes(2), cancellationToken);

        return exitCode == 0 ? null : output[^Math.Min(output.Length, 400)..].Trim();
    }

    private static async Task RunGitAsync(string repoPath, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var (exitCode, output) = await ProcessRunner.RunAsync(
            "git", arguments, repoPath, TimeSpan.FromMinutes(2), cancellationToken);
        if (exitCode != 0)
        {
            throw new InvalidOperationException($"git {arguments[0]} failed (exit {exitCode}): {output}");
        }
    }
}
