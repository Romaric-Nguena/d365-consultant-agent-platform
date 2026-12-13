using System.Text;
using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Jobs;

/// <summary>
/// Plugin pipeline on the git CLI and the dotnet CLI (F-502). Everything happens in the
/// client's plugins working copy: ticket branch, scaffolding from the conforming templates,
/// commits, build and unit tests. Build/test outputs are archived as artifacts so the
/// delivery report can quote them and a failure stays auditable.
/// </summary>
public sealed class PluginPipeline : IPluginPipeline
{
    /// <summary>Socle du projet : ecrit une fois, jamais reecrit — c'est du code que le client adapte.</summary>
    private static readonly string[] SharedTemplates =
        ["PluginBase.cs.template", "Plugin.csproj.template"];

    private readonly IRunLifecycleService _runs;
    private readonly IGitSnapshotWriter _git;
    private readonly IArtifactStore _artifacts;
    private readonly IActionLogStore _journal;
    private readonly IUsageRecorder _usage;
    private readonly PluginPipelineOptions _options;
    private readonly IPluginWorkspace? _workspace;

    public PluginPipeline(
        IRunLifecycleService runs,
        IGitSnapshotWriter git,
        IArtifactStore artifacts,
        IActionLogStore journal,
        IUsageRecorder usage,
        PluginPipelineOptions options,
        IPluginWorkspace? workspace = null)
    {
        _runs = runs;
        _git = git;
        _artifacts = artifacts;
        _journal = journal;
        _usage = usage;
        _options = options;
        _workspace = workspace;
    }

    public async Task<PluginBranchResult> CreateBranchAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        var (run, repo) = await ResolveAsync(runId, cancellationToken);
        var result = new PluginBranchResult(BranchName(run), repo, true, _workspace?.SelectedRepo);
        await JournalAsync(run, "create_plugin_branch", ActionOutcome.Success, result, cancellationToken);
        await RecordUsageAsync(run, "create_plugin_branch", "success", cancellationToken);
        return result;
    }

    public async Task<PluginScaffoldResult> ScaffoldAsync(
        Guid runId, ScaffoldPluginInput input, CancellationToken cancellationToken = default)
    {
        var (run, repo) = await ResolveAsync(runId, cancellationToken);
        var templates = ResolveTemplatesPath();

        var stepClass = PluginStepNaming.ClassNameFor(input.Stage, input.Message)
            ?? throw new PluginPipelineException(
                $"The {input.Message} / {input.Stage} combination falls outside the naming convention. "
                + "Covered messages: Create, Update, Delete; stages: PreValidation, PreOperation, "
                + "PostOperation. The step class name must be derivable from both.");

        var table = input.TableLogicalName.ToLowerInvariant();
        var tokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["{{ASSEMBLY}}"] = input.AssemblyName,
            ["{{NAMESPACE}}"] = input.Namespace,
            ["{{TABLE}}"] = table,
            ["{{STEP}}"] = stepClass,
            ["{{HANDLER}}"] = input.HandlerName,
            ["{{MESSAGE}}"] = input.Message,
            ["{{STAGE}}"] = input.Stage,
            ["{{DESCRIPTION}}"] = input.Description ?? $"Objectif {input.HandlerName}.",
        };

        var directory = Path.Combine(repo, input.ProjectDirectory);
        Directory.CreateDirectory(directory);

        var written = new List<string>();

        // 1. Le socle. Jamais reecrit : l'ecraser au scaffold suivant effacerait ce que le client
        //    y a adapte — PluginBase surtout, qui est du code partage par tous ses plugins.
        foreach (var template in SharedTemplates)
        {
            var cible = template == "Plugin.csproj.template"
                ? $"{input.AssemblyName}.csproj"
                : template.Replace(".template", string.Empty);

            var chemin = Path.Combine(directory, cible);
            if (File.Exists(chemin))
            {
                continue;
            }

            await File.WriteAllTextAsync(
                chemin, await RenduAsync(templates, template, tokens, cancellationToken), cancellationToken);
            written.Add(Chemin(input.ProjectDirectory, cible));
        }

        // 1bis. La solution, a la RACINE du depot (#91). Sans elle, Visual Studio ouvre des dossiers :
        //       pas d'Explorateur de tests, pas de F5, gestion NuGet degradee.
        var solutionRelative = SolutionWriter.EnsureSolution(repo, input.AssemblyName, input.ProjectDirectory);
        if (solutionRelative is not null)
        {
            written.Add(solutionRelative);
        }

        // 2. L'objectif : un fichier, sous Services/<table>/. On refuse d'ecraser — deux tickets qui
        //    choisiraient le meme nom doivent s'en apercevoir ici, pas en revue.
        var servicesDir = Path.Combine(directory, "Services", table);
        Directory.CreateDirectory(servicesDir);
        var handlerPath = Path.Combine(servicesDir, $"{input.HandlerName}.cs");

        // L'objectif existe deja : on ne le reecrit **jamais** — mais ce n'est pas une raison de
        // s'arreter. Le cas normal en TMA est un objectif qui se declenche sur PLUSIEURS messages :
        // un recalcul vaut a la creation comme a la modification. La version precedente refusait ici,
        // avant meme de regarder l'etape, donc le second message n'etait pas scaffoldable et il
        // fallait ecrire la classe d'etape a la main. Constate le 10/08/2026 en jouant #199.
        //
        // Ce que la refus protegeait — deux tickets qui choisissent le meme nom pour deux choses
        // differentes — n'est pas perdu : ce n'est simplement pas un refus, c'est une information.
        // Le resultat dit `objectiveReused`, donc la reutilisation se voit en revue au lieu de se
        // deviner, et un homonyme involontaire se repere la ou il se corrige.
        var objectiveReused = File.Exists(handlerPath);
        if (!objectiveReused)
        {
            await File.WriteAllTextAsync(
                handlerPath, await RenduAsync(templates, "Service.cs.template", tokens, cancellationToken), cancellationToken);
            written.Add(Chemin(input.ProjectDirectory, "Services", table, $"{input.HandlerName}.cs"));
        }

        // 3. L'etape. Le cas qui compte est le SECOND objectif : l'etape existe deja et il faut l'y
        //    ajouter, pas la recreer. C'est lui qui decide si la structure tient dans trois ans —
        //    une etape qui accumule ses objectifs, plutot qu'une etape par objectif.
        var tableDir = Path.Combine(directory, table);
        Directory.CreateDirectory(tableDir);
        var stepPath = Path.Combine(tableDir, $"{stepClass}.cs");
        var stepRelatif = Chemin(input.ProjectDirectory, table, $"{stepClass}.cs");

        var handlerRegistered = true;
        string? manualStep = null;

        if (!File.Exists(stepPath))
        {
            await File.WriteAllTextAsync(
                stepPath, await RenduAsync(templates, "Step.cs.template", tokens, cancellationToken), cancellationToken);
            written.Add(stepRelatif);
        }
        else
        {
            var existant = await File.ReadAllTextAsync(stepPath, cancellationToken);
            var ajoute = InsertObjective(existant, input.HandlerName);
            if (ajoute is null)
            {
                // La liste n'a pas ete reconnue : le consultant l'a remaniee. On ne reecrit pas du
                // code qu'on ne comprend pas — on dit exactement quoi poser, et ou.
                handlerRegistered = false;
                manualStep =
                    $"Add `new {input.HandlerName}(),` to the Objectives list of {stepRelatif}: "
                    + "its shape could not be recognised automatically.";
            }
            else
            {
                await File.WriteAllTextAsync(stepPath, ajoute, cancellationToken);
                written.Add(stepRelatif);
            }
        }

        // Cle de nom fort : Dataverse refuse une assembly de plugin non signee. Generee une fois par
        // projet et versionnee avec lui, pour que toutes les compilations gardent la meme identite.
        var keyPath = Path.Combine(directory, $"{input.AssemblyName}.snk");
        if (!File.Exists(keyPath))
        {
            await File.WriteAllBytesAsync(keyPath, StrongNameKey.Create(), cancellationToken);
            written.Add(Chemin(input.ProjectDirectory, $"{input.AssemblyName}.snk"));
        }

        if (await EnsureGitIgnoreAsync(repo, cancellationToken))
        {
            written.Add(".gitignore");
        }

        var commit = await _git.CommitAsync(
            repo, input.ProjectDirectory.Replace('\\', '/'),
            $"D365ConsultantAgent: {input.HandlerName} sur {table}/{stepClass} ({run.WorkItemId})", cancellationToken);

        // Meme regle qu'au commit (#59) : le projet genere part vers le depot du client tout de
        // suite. Un scaffold qui reste local n'est pas relisible, et personne ne peut reprendre.
        var pushError = await _git.TryPushAsync(repo, TicketBranch.For(run), cancellationToken);

        var result = new PluginScaffoldResult(
            TicketBranch.For(run),
            written,
            Chemin(input.ProjectDirectory, $"{input.AssemblyName}.csproj"),
            commit.CommitId,
            pushError is null,
            pushError,
            stepClass,
            handlerRegistered,
            manualStep,
            objectiveReused);
        await JournalAsync(run, "scaffold_plugin", ActionOutcome.Success, result, cancellationToken);
        await RecordUsageAsync(run, "scaffold_plugin", "success", cancellationToken);
        return result;
    }

    private static string Normaliser(string chemin) => chemin.Replace('\\', '/').Trim();

    /// <summary>
    /// Les fichiers qui reviendraient sous une version deja commitee par ce run (#99).
    ///
    /// <para>La comparaison se fait contre <c>HEAD</c> : un contenu identique a HEAD n'est pas une
    /// regression (c'est un no-op), un contenu inedit non plus. Seul le retour exact a un etat
    /// anterieur <b>du run lui-meme</b> compte — c'est la signature d'un tampon d'IDE reecrit
    /// par-dessus le travail de l'agent, pas d'une annulation deliberee.</para>
    /// </summary>
    private async Task<IReadOnlyList<string>> RegressionsAsync(
        Run run, string repo, IReadOnlyList<PluginFile> files, CancellationToken cancellationToken)
    {
        var journal = await _journal.GetByRunAsync(run.Id, cancellationToken);
        var commits = journal
            .Where(e => e.ToolName == "commit_files" && e.Outcome == ActionOutcome.Success)
            .Select(e => CommitId(e.PayloadJson))
            .Where(c => !string.IsNullOrWhiteSpace(c))
            .Select(c => c!)
            .Distinct()
            .ToList();

        if (commits.Count == 0)
        {
            return [];
        }

        var constats = new List<string>();
        foreach (var fichier in files)
        {
            var chemin = Normaliser(fichier.RelativePath);
            var courant = await _git.ReadFileAtCommitAsync(repo, "HEAD", chemin, cancellationToken);
            if (courant is null || Memes(courant, fichier.Content))
            {
                continue;
            }

            foreach (var commit in commits)
            {
                var ancien = await _git.ReadFileAtCommitAsync(repo, commit, chemin, cancellationToken);
                if (ancien is not null && Memes(ancien, fichier.Content))
                {
                    constats.Add(
                        $"{chemin} would revert word for word to the version of commit {commit[..Math.Min(8, commit.Length)]}, "
                        + "which this run wrote itself, while the branch carries a newer one: "
                        + "work already delivered would be erased.");
                    break;
                }
            }
        }

        return constats;
    }

    /// <summary>Compare deux contenus sans se laisser distraire par les fins de ligne.</summary>
    private static bool Memes(string a, string b) =>
        a.Replace("\r\n", "\n").TrimEnd() == b.Replace("\r\n", "\n").TrimEnd();

    private static string? CommitId(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.TryGetProperty("CommitId", out var valeur) ? valeur.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Resout un chemin relatif dans le depot, en refusant tout ce qui n'y appartient pas.
    ///
    /// <para>Deux gardes, et la seconde compte autant que la premiere : sortir du depot, et toucher
    /// a <c>.git</c>. Le premier controle est deja celui des ecritures ; le second devient vital des
    /// lors qu'on sait <b>supprimer</b> — effacer un fichier de <c>.git</c> ne casse pas un projet,
    /// il casse son historique, et c'est irrattrapable depuis le poste.</para>
    /// </summary>
    private static string CheminSur(string repo, string relative, string origine)
    {
        var segments = relative.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Any(s => string.Equals(s, ".git", StringComparison.OrdinalIgnoreCase)))
        {
            throw new PluginPipelineException(
                $"'{origine}' touches the .git folder: that is the client's history, not their code.");
        }

        var target = Path.GetFullPath(Path.Combine(repo, relative));
        if (!target.StartsWith(Path.GetFullPath(repo), StringComparison.OrdinalIgnoreCase))
        {
            throw new PluginPipelineException($"Path '{origine}' escapes the plugins repository.");
        }

        return target;
    }

    private static string Chemin(params string[] parts) => Path.Combine(parts).Replace('\\', '/');

    private async Task<string> RenduAsync(
        string templates, string template, IReadOnlyDictionary<string, string> tokens, CancellationToken cancellationToken)
    {
        var source = Path.Combine(templates, template);
        if (!File.Exists(source))
        {
            throw new PluginPipelineException(
                $"Template '{template}' not found under '{templates}' (D365ConsultantAgent:Plugins:TemplatesPath).");
        }

        var contenu = await File.ReadAllTextAsync(source, cancellationToken);
        foreach (var (token, valeur) in tokens)
        {
            contenu = contenu.Replace(token, valeur, StringComparison.Ordinal);
        }

        return contenu;
    }

    /// <summary>
    /// Ajoute l'appel d'un objectif dans le corps d'une etape existante, ou rend <b>null</b> si ce
    /// corps n'a pas ete reconnu.
    ///
    /// <para>C'est le geste du <b>second</b> ticket sur une meme etape : une ligne d'appel de plus,
    /// a la suite des precedentes. Une etape qui accumule ses objectifs, plutot qu'une etape de
    /// plugin par objectif — dix objectifs en trois ans resteraient dix lignes lisibles et
    /// <b>une seule</b> invocation du pipeline.</para>
    ///
    /// <para>Insertion volontairement litterale : on trouve la fermeture du corps et on pose la
    /// ligne juste avant, en reprenant son indentation. Toute forme inattendue rend null plutot que
    /// de tenter une reecriture — modifier du code client au juge est pire que ne rien faire, et le
    /// consultant recoit alors la ligne exacte a poser.</para>
    ///
    /// <para>Idempotent : un objectif deja appele n'est pas ajoute deux fois (rejeu d'un ticket).</para>
    /// </summary>
    internal static string? InsertObjective(string source, string objectiveName)
    {
        var appel = $"new {objectiveName}(context).Execute();";
        if (source.Contains(appel, StringComparison.Ordinal))
        {
            return source;
        }

        var ancre = source.IndexOf("ExecutePlugin(PluginContext context)", StringComparison.Ordinal);
        if (ancre < 0)
        {
            return null;
        }

        var ouverture = source.IndexOf('{', ancre);
        if (ouverture < 0)
        {
            return null;
        }

        var fermeture = source.IndexOf('}', ouverture);
        if (fermeture < 0)
        {
            return null;
        }

        // Indentation reprise du dernier appel, pour que le fichier reste homogene.
        var corps = source[(ouverture + 1)..fermeture];
        var derniere = corps.Split('\n').LastOrDefault(l => l.Contains(").Execute();", StringComparison.Ordinal));
        var indentation = derniere is null
            ? "            "
            : new string(derniere.TakeWhile(char.IsWhiteSpace).ToArray());

        // On insere au DEBUT de la ligne de l'accolade fermante, pas juste avant l'accolade (#85).
        //
        // La version precedente ecrivait `source[..fermeture] + indentation + appel`. Or ce qui
        // precede l'accolade, c'est deja sa propre indentation : la ligne ajoutee recevait donc la
        // somme des deux (28 espaces au lieu de 16), et l'accolade fermante, poussee derriere le
        // retour a la ligne, se retrouvait colonne zero. Le code compilait, donc rien ne le disait —
        // mais un consultant qui ouvre le fichier voit d'abord un formatage casse, et n'a plus
        // aucune raison de faire confiance au reste (meme terrain que #77).
        var debutLigneFermeture = source.LastIndexOf('\n', fermeture) + 1;
        if (source[debutLigneFermeture..fermeture].Any(c => !char.IsWhiteSpace(c)))
        {
            // Accolade en fin de ligne de code : forme inattendue. On s'en tient a la doctrine de
            // cette methode — ne pas reecrire du code client au juge, et rendre la ligne exacte.
            return null;
        }

        return source[..debutLigneFermeture] + indentation + appel + "\n" + source[debutLigneFermeture..];
    }

    public async Task<WebResourceScaffoldResult> ScaffoldWebResourceAsync(
        Guid runId, ScaffoldWebResourceInput input, CancellationToken cancellationToken = default)
    {
        var (run, repo) = await ResolveAsync(runId, cancellationToken);

        var kind = input.Kind.Trim().ToLowerInvariant();
        var template = kind switch
        {
            "form" => "Form.js.template",
            "ribbon" => "Ribbon.js.template",
            _ => throw new PluginPipelineException(
                $"Type de web resource inconnu « {input.Kind} ». Attendu : form ou ribbon."),
        };

        var table = input.TableLogicalName.ToLowerInvariant();
        var prefix = input.Prefix.Trim().ToLowerInvariant().TrimEnd('_');

        // Nom de fichier = nom Dataverse, en minuscules : <prefixe>_<table><composant>.js.
        //
        // Le projet de reference du client melange trois casses (contoso_AccountForm.js,
        // contoso_Order.Ribbon.js, contoso_OrderDetailRibbon.js). On ne peut pas s'aligner sur une
        // incoherence, et surtout `upsert_webresource` applique deja la convention du profil : un
        // fichier genere hors convention serait refuse a la publication. L'arborescence vient de
        // l'exemple, le nom vient de la regle.
        var fileName = $"{prefix}_{table}{kind}.js";
        var relative = $"WebResources/Scripts/{table}/{fileName}";

        var target = Path.Combine(repo, relative.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(target))
        {
            throw new PluginPipelineException(
                $"Web resource '{relative}' already exists: edit it rather than regenerate it. "
                + "Scaffolding never overwrites code.");
        }

        Directory.CreateDirectory(Path.GetDirectoryName(target)!);

        var tokens = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["{{NAMESPACE}}"] = input.Namespace,
            ["{{OBJECT}}"] = ObjectName(table, prefix),
            ["{{TABLE}}"] = table,
            ["{{DESCRIPTION}}"] = input.Description ?? $"Script {kind} de {table}.",
        };

        await File.WriteAllTextAsync(
            target, await RenduAsync(ResolveTemplatesPath("webresource"), template, tokens, cancellationToken),
            cancellationToken);

        if (await EnsureGitIgnoreAsync(repo, cancellationToken))
        {
            // Rien a ajouter au resultat : le .gitignore n'est pas la web resource.
        }

        var commit = await _git.CommitAsync(
            repo, "WebResources", $"D365ConsultantAgent: web resource {fileName} ({run.WorkItemId})", cancellationToken);
        var pushError = await _git.TryPushAsync(repo, TicketBranch.For(run), cancellationToken);

        var result = new WebResourceScaffoldResult(
            relative, $"{prefix}_/{table}/{fileName}", commit.CommitId, pushError is null, pushError);
        await JournalAsync(run, "scaffold_webresource", ActionOutcome.Success, result, cancellationToken);
        await RecordUsageAsync(run, "scaffold_webresource", "success", cancellationToken);
        return result;
    }

    /// <summary>
    /// Le nom de l'objet dans le namespace JS : la table sans son prefixe, en PascalCase.
    ///
    /// <para><c>contoso_expensereport</c> devient <c>Expensereport</c> — on ne devine pas les coupures
    /// de mots, faute de quoi <c>expensereport</c> deviendrait <c>ExpenseReport</c> pour l'un et
    /// <c>Expensereport</c> pour l'autre selon le dictionnaire employe. Le consultant renomme s'il
    /// prefere ; une regle previsible vaut mieux qu'une regle intelligente et instable.</para>
    /// </summary>
    private static string ObjectName(string table, string prefix)
    {
        var sansPrefixe = table.StartsWith($"{prefix}_", StringComparison.OrdinalIgnoreCase)
            ? table[(prefix.Length + 1)..]
            : table;

        return sansPrefixe.Length == 0
            ? "Table"
            : char.ToUpperInvariant(sansPrefixe[0]) + sansPrefixe[1..];
    }

    public async Task<PluginCommitResult> CommitFilesAsync(
        Guid runId, IReadOnlyList<PluginFile> files, string message,
        IReadOnlyList<string>? deletedPaths = null, CancellationToken cancellationToken = default)
    {
        var (run, repo) = await ResolveAsync(runId, cancellationToken);
        var suppressions = deletedPaths ?? [];
        if (files.Count == 0 && suppressions.Count == 0)
        {
            throw new ArgumentException("At least one file to write or to delete is required.");
        }

        // Un meme chemin ecrit ET supprime est une contradiction, pas une precedence a arbitrer :
        // quel que soit l'ordre choisi, l'appelant obtiendrait le contraire de la moitie de sa
        // demande sans le savoir. On refuse plutot que de trancher a sa place.
        // Lisibilite du code ecrit chez le CLIENT (#96). Le 14/08/2026, un fichier metier est parti
        // avec une ligne de 6 912 caracteres — cinq methodes bout a bout. Il compilait, les tests
        // passaient, la PR se serait ouverte. Le produit sait a quoi ressemble du C# bien forme :
        // le laisser passer en silence, c'est livrer un depot que personne ne peut relire.
        var formatages = files
            .Select(f => (Fichier: Normaliser(f.RelativePath),
                          Constat: SourceFormatting.Inspect(Normaliser(f.RelativePath), f.Content)))
            .Where(x => x.Constat is not null)
            .ToList();

        var bloquants = formatages.Where(x => SourceFormatting.IsBlocking(x.Fichier)).ToList();
        if (bloquants.Count > 0)
        {
            throw new PluginPipelineException(
                string.Join(" ", bloquants.Select(b => b.Constat))
                + " (A minified file is legitimate in JavaScript; in C#, it is not.)");
        }

        // Regression pure (#99). Le 14/08/2026, la copie de travail du consultant portait, en
        // modifications non commitees, la version d'AVANT le ticket : Visual Studio avait les
        // fichiers ouverts depuis avant les commits de l'agent et a reecrit ses tampons par-dessus.
        // Un commit de plus et le travail du ticket repartait a zero — ca compile, les tests de la
        // regle pure passent toujours, personne ne voit rien.
        //
        // On ne refuse PAS tout retour en arriere : annuler une evolution est un geste legitime. On
        // refuse le seul cas ou l'accident est quasi certain — le fichier revient exactement sous
        // une version que CE run a lui-meme commitee, alors que HEAD en porte une autre.
        var regressions = await RegressionsAsync(run, repo, files, cancellationToken);
        if (regressions.Count > 0)
        {
            throw new PluginPipelineException(
                string.Join(" ", regressions)
                + " If this rollback is intended, commit it from your IDE: the tool cannot tell an "
                + "undo from an overwrite, and getting it wrong here costs the ticket.");
        }

        var ecrits = files.Select(f => Normaliser(f.RelativePath)).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var conflits = suppressions.Select(Normaliser).Where(ecrits.Contains).ToList();
        if (conflits.Count > 0)
        {
            throw new PluginPipelineException(
                $"Chemin(s) a la fois ecrit(s) et supprime(s) : {string.Join(", ", conflits)}. "
                + "Choisissez l'un ou l'autre.");
        }

        var written = new List<string>();
        foreach (var file in files)
        {
            var relative = Normaliser(file.RelativePath);
            var target = CheminSur(repo, relative, file.RelativePath);

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            await File.WriteAllTextAsync(target, file.Content, cancellationToken);
            written.Add(relative);
        }

        // #75 — les suppressions, pour que renommer ou deplacer un fichier passe par l'outil.
        // Elles viennent APRES les ecritures : un renommage ecrit la cible avant de retirer la
        // source, donc rien n'est jamais absent entre les deux.
        var supprimes = new List<string>();
        foreach (var chemin in suppressions)
        {
            var relative = Normaliser(chemin);
            var target = CheminSur(repo, relative, chemin);

            if (Directory.Exists(target))
            {
                throw new PluginPipelineException(
                    $"'{chemin}' is a folder. Delete files one by one: wiping a whole tree on a "
                    + "single keyword is far too easy to trigger by mistake.");
            }

            // Deja absent : on tolere. Rejouer un ticket de refactor doit rester possible, et
            // echouer sur « ce fichier n'existe plus » transformerait un rejeu inoffensif en panne.
            if (File.Exists(target))
            {
                File.Delete(target);
                supprimes.Add(relative);
            }
        }

        // ⚠️ Ce commit porte sur « . », c'est-à-dire TOUT le dépôt — et c'est par là que les sorties
        // de compilation y sont entrées. D'où la garantie juste avant : sans `.gitignore`, chaque
        // commit de code embarque le contenu de bin/ et obj/. Un plugin qui évolue ne passe jamais
        // par le scaffold, donc c'est ici, et pas seulement là-bas, que le dépôt doit être protégé.
        if (await EnsureGitIgnoreAsync(repo, cancellationToken))
        {
            written.Add(".gitignore");
        }

        // Un seul commit pour le lot — l'historique du ticket reste lisible en revue — mais **ciblé**
        // sur les chemins écrits et supprimés. Depuis que la copie de travail peut être celle du
        // consultant, un `git add .` emporterait son travail en cours dans le commit de l'agent.
        var chemins = written.Concat(supprimes).Distinct(StringComparer.Ordinal).ToList();
        var commit = await _git.CommitPathsAsync(
            repo, chemins, $"D365ConsultantAgent: {message} ({run.WorkItemId})", cancellationToken);

        // Pousser fait partie du travail, pas d'une étape ultérieure (#59) : du code de plugin
        // déployé dans Dataverse mais absent du dépôt du client est exactement l'écart que la TMA ne
        // pardonne pas. Un échec de push ne perd PAS le commit — il est signalé, pas subi.
        var pushError = await _git.TryPushAsync(repo, TicketBranch.For(run), cancellationToken);

        // Ce qui reste modifié appartient au consultant : on ne le commite pas, et on le **dit**.
        // Sans cette ligne, il ne saurait pas si son travail a été pris, ignoré ou perdu.
        var restant = await _git.ListPendingChangesAsync(repo, cancellationToken);

        var result = new PluginCommitResult(
            written, commit.CommitId, commit.Changed, pushError is null, pushError, supprimes,
            restant.Count == 0 ? null : restant,
            // Non bloquant, mais dit : un .js minifie passe, et le consultant sait qu'il l'a fait.
            formatages.Count == 0 ? null : formatages.Select(f => f.Constat!).ToList(),
            // #133 : le depot voyage avec le commit, sinon la livraison ne sait pas ou ouvrir la
            // pull request de revue quand le ticket n'a produit que du JavaScript.
            _workspace?.SelectedRepo);
        await JournalAsync(run, "commit_files", ActionOutcome.Success, result, cancellationToken);
        await RecordUsageAsync(run, "commit_files", "success", cancellationToken);
        return result;
    }

    /// <summary>
    /// Patch ciblé d'une source d'application canvas, puis commit (ADR-022).
    ///
    /// <para>Le chemin est celui du C# d'un plugin, délibérément : on relit le fichier du dépôt, on
    /// remplace <b>une ligne</b>, et on repart par <see cref="CommitFilesAsync"/> — donc par le
    /// garde-fou de formatage (#96), la détection de régression (#99) et le push. Rien de neuf n'est
    /// bâti : une fois l'intégration Git activée côté client, un <c>.pa.yaml</c> est un fichier de
    /// plus dans le dépôt.</para>
    /// </summary>
    public async Task<CanvasSourcePatchResult> PatchCanvasSourceAsync(
        Guid runId, CanvasSourcePatchInput input, CancellationToken cancellationToken = default)
    {
        var (run, repo) = await ResolveAsync(runId, cancellationToken);

        var chemin = (input.FilePath ?? string.Empty).Replace('\\', '/').Trim();
        if (!chemin.EndsWith(".pa.yaml", StringComparison.OrdinalIgnoreCase))
        {
            throw new PluginPipelineException(
                $"'{chemin}' is not a canvas app source file. Only '.pa.yaml' files are. The other "
                + "files inside a .msapp — the JSON ones in particular — are not stable between save "
                + "and load cycles: editing them would lose the work without warning.");
        }

        // Le format ne se lit comme du source QUE dans un dossier Src : Microsoft l'ecrit.
        if (!chemin.Contains("/Src/", StringComparison.OrdinalIgnoreCase)
            && !chemin.StartsWith("Src/", StringComparison.OrdinalIgnoreCase))
        {
            throw new PluginPipelineException(
                $"'{chemin}' is not inside a 'Src' folder. Only the .pa.yaml files under Src are "
                + "usable source; elsewhere they are working files the platform rewrites.");
        }

        var complet = Path.GetFullPath(Path.Combine(repo, chemin));

        // On refuse de sortir du depot : un chemin remontant (« ../ ») ecrirait hors copie de travail.
        if (!complet.StartsWith(Path.GetFullPath(repo), StringComparison.OrdinalIgnoreCase))
        {
            throw new PluginPipelineException($"Path '{chemin}' escapes the client's repository.");
        }

        if (!File.Exists(complet))
        {
            throw new PluginPipelineException(
                $"No file '{chemin}' in the client's repository. A canvas app source only lands "
                + "there when **Power Platform Git integration** is enabled on the solution, on the "
                + "client side, and the app has been **published** from Power Apps Studio — a maker's "
                + "changes are only committed on publish. Without that there is nothing to patch, and "
                + "it is an environment configuration matter, not a defect.");
        }

        var avant = await File.ReadAllTextAsync(complet, cancellationToken);

        CanvasYamlPatchResult patch;
        try
        {
            patch = CanvasYamlPatch.PatchProperty(avant, input.ControlName, input.PropertyName, input.Formula);
        }
        catch (CanvasYamlException ex)
        {
            await JournalAsync(run, "patch_canvas_source", ActionOutcome.Refused,
                new { chemin, input.ControlName, input.PropertyName, motif = ex.Message }, cancellationToken);
            throw new PluginPipelineException(ex.Message);
        }

        var commit = await CommitFilesAsync(
            runId,
            [new PluginFile(chemin, patch.Content)],
            $"fix({run.WorkItemId}): {input.ControlName}.{input.PropertyName} in {Path.GetFileName(chemin)}",
            deletedPaths: null,
            cancellationToken);

        // L'ancienne formule est journalisee : un patch cible doit pouvoir se defaire.
        await JournalAsync(run, "patch_canvas_source", ActionOutcome.Success,
            new
            {
                chemin,
                input.ControlName,
                input.PropertyName,
                ancienne = patch.PreviousFormula,
                nouvelle = input.Formula,
                commit.CommitId,
                commit.Pushed,
            },
            cancellationToken);

        var suite = commit.Pushed
            ? " Pushed to the remote: the platform will pick it up at the solution's next sync, and "
                + "the change is reviewable in a pull request."
            : " WARNING: the commit was NOT pushed — while it stays on this workstation, the platform "
                + "will never pick it up.";

        return new CanvasSourcePatchResult(
            chemin, input.ControlName, input.PropertyName, patch.PreviousFormula, input.Formula,
            commit.CommitId, commit.Pushed,
            $"'{input.ControlName}.{input.PropertyName}': '{patch.PreviousFormula}' → "
            + $"'{input.Formula}'." + suite,
            commit.PushError);
    }

    public async Task<PluginBuildResult> BuildAsync(Guid runId, string projectPath, CancellationToken cancellationToken = default)
    {
        var build = await RunDotnetAsync(
            runId, "build_plugin", ["build", projectPath, "-c", "Release", "--nologo"], projectPath, cancellationToken);

        if (!build.Succeeded)
        {
            return build;
        }

        // Le passage de relais poste → serveur (ADR-016) : l'assembly voyage par artefact, puis
        // `upsert_plugin_assembly` l'enregistre dans Dataverse avec le secret du coffre. Le poste
        // n'a donc jamais besoin d'identifiants client, et le serveur jamais d'une copie de travail.
        var (run, repo) = await ResolveAsync(runId, cancellationToken);
        var assemblyRef = await ArchiveAssemblyAsync(run, repo, projectPath, cancellationToken);
        return build with { AssemblyArtifactRef = assemblyRef };
    }

    /// <summary>
    /// Archive l'assembly produite par la compilation Release.
    ///
    /// <para>On cherche ce que le build a <b>réellement écrit</b> plutôt que de déduire le chemin du
    /// csproj : la cible peut changer sans que le nom du projet bouge, et un chemin deviné se casse
    /// en silence.</para>
    /// </summary>
    private async Task<string?> ArchiveAssemblyAsync(
        Run run, string repo, string projectPath, CancellationToken cancellationToken)
    {
        var fullProject = Path.GetFullPath(Path.Combine(repo, projectPath));
        var assemblyName = Path.GetFileNameWithoutExtension(fullProject);
        var assemblyPath = Directory
            .EnumerateFiles(Path.GetDirectoryName(fullProject)!, $"{assemblyName}.dll", SearchOption.AllDirectories)
            .Where(f => f.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(File.GetLastWriteTimeUtc)
            .FirstOrDefault();

        if (assemblyPath is null)
        {
            // Compilation réussie sans assembly trouvable : on ne l'invente pas. Le journal dit
            // « compilé », l'absence de référence dit « rien à déployer » — deux informations
            // exactes valent mieux qu'une référence fausse.
            return null;
        }

        using var stream = File.OpenRead(assemblyPath);
        return await _artifacts.SaveAsync(
            new ArtifactLocation(run.WorkItemId, run.Id, $"{assemblyName}.dll"),
            stream, "application/octet-stream", cancellationToken);
    }

    public Task<PluginBuildResult> RunTestsAsync(Guid runId, string testProjectPath, CancellationToken cancellationToken = default) =>
        RunDotnetAsync(runId, "run_unit_tests", ["test", testProjectPath, "--nologo"], testProjectPath, cancellationToken);

    /// <summary>
    /// Langue forcée pour lire le décompte de tests : analyser une sortie traduite ferait dépendre
    /// le verdict de la locale du poste du consultant.
    /// </summary>
    private static readonly Dictionary<string, string> SortieEnAnglais = new()
    {
        ["DOTNET_CLI_UI_LANGUAGE"] = "en",
    };

    /// <summary>
    /// Garantit que le dépôt du client a un <c>.gitignore</c>, et rend <b>true</b> s'il vient d'être
    /// créé.
    ///
    /// <para><b>Ce que son absence coûtait, mesuré le 03/08/2026</b> : le dépôt de sources d'un
    /// client portait <b>130 fichiers de bin/ et obj/ sur 137 suivis</b>, et son clone
    /// <b>échouait</b> sous Windows — les assemblies satellites localisées du moteur de test
    /// dépassent la limite de longueur de chemin. Un consultant ne pouvait littéralement pas
    /// récupérer le code de son propre client.</para>
    ///
    /// <para>Appelé au scaffold <b>et</b> avant tout commit de fichiers : un plugin qui évolue
    /// (ticket suivant, dépôt déjà en place) ne passe jamais par le scaffold, et c'est justement là
    /// que le dépôt existant a besoin d'être protégé.</para>
    ///
    /// <para>Jamais réécrit s'il existe : le client a le droit d'avoir adapté le sien.</para>
    /// </summary>
    private async Task<bool> EnsureGitIgnoreAsync(string repo, CancellationToken cancellationToken)
    {
        var chemin = Path.Combine(repo, ".gitignore");
        if (File.Exists(chemin))
        {
            return false;
        }

        var modele = Path.Combine(ResolveTemplatesPath(), "gitignore.template");
        if (!File.Exists(modele))
        {
            return false;
        }

        await File.WriteAllTextAsync(
            chemin, await File.ReadAllTextAsync(modele, cancellationToken), cancellationToken);
        // #178 — un message de commit part dans le depot du CLIENT et y reste pour toujours.
        // Celui-ci etait en francais au milieu de messages anglais, dans un depot dont tout le
        // reste est en anglais. Constate le 28/08/2026 sur une capture du depot Contoso.
        await _git.CommitAsync(
            repo, ".gitignore", "D365ConsultantAgent: ignore build output (bin/obj)", cancellationToken);
        return true;
    }

    private async Task<PluginBuildResult> RunDotnetAsync(
        Guid runId, string toolName, string[] arguments, string projectPath, CancellationToken cancellationToken)
    {
        var (run, repo) = await ResolveAsync(runId, cancellationToken);
        var fullPath = Path.GetFullPath(Path.Combine(repo, projectPath));
        if (!File.Exists(fullPath))
        {
            throw new PluginPipelineException($"Project '{projectPath}' does not exist in the plugins repository.");
        }

        var tests = toolName == "run_unit_tests";
        var (exitCode, output) = await ProcessRunner.RunAsync(
            "dotnet", arguments, repo, TimeSpan.FromMinutes(_options.TimeoutMinutes), cancellationToken,
            tests ? SortieEnAnglais : null);

        // The output is archived BEFORE the verdict: a failed build stays auditable.
        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(output));
        var artifactRef = await _artifacts.SaveAsync(
            new ArtifactLocation(run.WorkItemId, run.Id, $"{toolName}-{DateTime.UtcNow:yyyyMMddHHmmss}.log"),
            stream, "text/plain", cancellationToken);

        var counts = tests ? DotnetTestSummary.Parse(output) : null;
        var succeeded = exitCode == 0;
        var sortie = Tail(output);

        // #67 — « aucun test » n'est pas un succès. `dotnet test` sort en code 0 sur un projet vide :
        // s'en tenir au code aurait affiché « tests verts » pour une couverture inexistante. On ne
        // refuse que sur un décompte LU à zéro ; un décompte illisible (`null`) laisse le verdict au
        // code de sortie, parce que fabriquer un échec depuis sa propre incapacité à lire serait le
        // défaut symétrique de celui qu'on ferme.
        if (counts is { Total: 0 })
        {
            succeeded = false;
            sortie = "No test ran: this project holds none, or none matched the filter. "
                + "An empty test project still exits successfully, hence this refusal — without it the "
                + "ticket would show 'green tests' for coverage that does not exist.\n\n" + sortie;
        }

        var result = new PluginBuildResult(
            succeeded, $"dotnet {string.Join(' ', arguments)}", sortie, artifactRef, Tests: counts);
        await JournalAsync(run, toolName, result.Succeeded ? ActionOutcome.Success : ActionOutcome.Refused,
            new { result.Command, result.Succeeded, result.ArtifactRef, result.Tests }, cancellationToken);
        await RecordUsageAsync(run, toolName, result.Succeeded ? "success" : "failed", cancellationToken);
        return result;
    }

    /// <summary>Last lines of the output: enough to act on, small enough for a tool response.</summary>
    private static string Tail(string output, int maxChars = 4000) =>
        output.Length <= maxChars ? output : "…\n" + output[^maxChars..];

    /// <summary>
    /// Racine des modeles. <paramref name="famille"/> vaut « plugin » ou « webresource » : deux jeux
    /// distincts, car un script de formulaire et une classe de plugin n'ont rien en commun.
    /// </summary>
    private string ResolveTemplatesPath(string famille = "plugin") =>
        string.IsNullOrWhiteSpace(_options.TemplatesPath)
            ? Path.Combine(AppContext.BaseDirectory, "templates", famille)
            : Path.Combine(_options.TemplatesPath!, "..", famille);

    private async Task<(Run Run, string Repo)> ResolveAsync(Guid runId, CancellationToken cancellationToken)
    {
        var run = await _runs.GetAsync(runId, cancellationToken) ?? throw new RunNotFoundException(runId);

        // F-707 : la copie de travail est celle **du client**, plus un chemin unique d'hôte partagé
        // par tout le monde — une branche de plugin pouvait sinon atterrir dans le dépôt d'un autre.
        string repo;
        if (_workspace is not null)
        {
            repo = await _workspace.GetWorkingCopyAsync(cancellationToken);
        }
        else if (string.IsNullOrWhiteSpace(_options.RepoPath) || !Directory.Exists(_options.RepoPath))
        {
            throw new PluginPipelineException(
                "No plugins repository configured: set D365ConsultantAgent:Plugins:RepoPath to a git working copy.");
        }
        else
        {
            repo = _options.RepoPath!;
        }

        // Les tools d'un ticket travaillent sur la branche de ce ticket — on l'etablit ici plutot
        // que de supposer que la copie y est restee. Elle est LOCALE au poste : effacee par un
        // nettoyage, absente sur une autre machine, laissee ailleurs par un autre ticket. Sans
        // cette ligne, `build_plugin` compile ce qui traine — sur un vrai depot client, il
        // trouverait d'AUTRES projets de plugin et rendrait une assembly plausible ne contenant
        // pas le travail du ticket. Une erreur franche vaudrait mieux ; un succes faux, non.
        //
        // Reprise et non recreation : la branche porte peut-etre deja du travail — celui de
        // l'etape precedente, ou des commits qu'un consultant vient de pousser depuis Visual Studio.
        await _git.CheckoutTicketBranchAsync(repo, BranchName(run), cancellationToken);
        return (run, repo);
    }

    /// <summary>Le nom de branche d'un ticket, en un seul endroit : les tools doivent tous viser le meme.</summary>
    private static string BranchName(Run run) => TicketBranch.For(run);

    private Task JournalAsync(Run run, string toolName, ActionOutcome outcome, object payload, CancellationToken cancellationToken) =>
        _journal.AppendAsync(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = toolName,
            Outcome = outcome,
            PayloadJson = JsonSerializer.Serialize(payload),
        }, cancellationToken);

    private Task RecordUsageAsync(Run run, string toolName, string outcome, CancellationToken cancellationToken) =>
        _usage.RecordAsync(UsageKind.WriteToolCall, 1, "call", run.Id, run.WorkItemId,
            $$"""{"tool":"{{toolName}}","outcome":"{{outcome}}"}""", cancellationToken);
}
