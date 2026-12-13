using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Dataverse;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Jobs;

/// <summary>
/// Plugin assembly deployment (F-502). `pac plugin push` only UPDATES an already registered
/// plugin (it requires --pluginId), so first registration goes through the SDK — exactly what
/// the Plugin Registration Tool does, and fully scriptable: build in Release, then create or
/// update the pluginassembly and its plugintype records (sandbox isolation, database source).
/// Dependencies are never merged (ILMerge is unsupported): they ship as plugin packages.
/// </summary>
public sealed class PluginDeployer : IPluginDeployer
{
    private readonly IRunLifecycleService _runs;
    private readonly IDataverseGateway _dataverse;
    private readonly IActionLogStore _journal;
    private readonly IUsageRecorder _usage;
    private readonly PluginPipelineOptions _options;
    private readonly IPluginWorkspace? _workspace;
    private readonly IArtifactStore? _artifacts;
    private readonly SchemaReferenceChecker? _schema;

    public PluginDeployer(
        IRunLifecycleService runs,
        IDataverseGateway dataverse,
        IActionLogStore journal,
        IUsageRecorder usage,
        PluginPipelineOptions options,
        IPluginWorkspace? workspace = null,
        IArtifactStore? artifacts = null,
        IKnowledgeStore? knowledge = null)
    {
        _runs = runs;
        _dataverse = dataverse;
        _journal = journal;
        _usage = usage;
        _options = options;
        _workspace = workspace;
        _artifacts = artifacts;

        // #84 : sans index de metadonnees, on ne peut rien affirmer sur ce que l'environnement
        // contient — et on se tait, plutot que d'avertir a tort.
        _schema = knowledge is null ? null : new SchemaReferenceChecker(knowledge);
    }

    public async Task<PluginDeployResult> DeployAsync(
        Guid runId, string projectPath, IReadOnlyList<string> pluginTypeNames, CancellationToken cancellationToken = default)
    {
        var run = await _runs.GetAsync(runId, cancellationToken) ?? throw new RunNotFoundException(runId);

        // F-707 : le dépôt du client, pas le chemin d'hôte partagé (voir TenantPluginWorkspace).
        var repoPath = _workspace is not null
            ? await _workspace.GetWorkingCopyAsync(cancellationToken)
            : _options.RepoPath;
        if (string.IsNullOrWhiteSpace(repoPath) || !Directory.Exists(repoPath))
        {
            throw new PluginPipelineException(
                "No plugins repository configured: set D365ConsultantAgent:Plugins:RepoPath to a git working copy.");
        }

        if (pluginTypeNames.Count == 0)
        {
            throw new PluginPipelineException(
                "At least one plugin type name is required (namespace.Class, as scaffolded).");
        }

        var fullProject = Path.GetFullPath(Path.Combine(repoPath!, projectPath));
        if (!File.Exists(fullProject))
        {
            throw new PluginPipelineException($"Project '{projectPath}' does not exist in the plugins repository.");
        }

        try
        {
            // Release build, then locate the produced assembly next to the project.
            var (exitCode, output) = await ProcessRunner.RunAsync(
                "dotnet", ["build", fullProject, "-c", "Release", "--nologo"],
                repoPath, TimeSpan.FromMinutes(_options.TimeoutMinutes), cancellationToken);
            if (exitCode != 0)
            {
                throw new PluginPipelineException(
                    $"The plugin project does not build, nothing was deployed. Output tail: {Tail(output, 1500)}");
            }

            var assemblyName = Path.GetFileNameWithoutExtension(fullProject);
            var assemblyPath = Directory
                .EnumerateFiles(Path.GetDirectoryName(fullProject)!, $"{assemblyName}.dll", SearchOption.AllDirectories)
                .Where(f => f.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(File.GetLastWriteTimeUtc)
                .FirstOrDefault()
                ?? throw new PluginPipelineException($"Built assembly '{assemblyName}.dll' not found under the project's Release output.");

            var version = System.Diagnostics.FileVersionInfo.GetVersionInfo(assemblyPath).FileVersion ?? "1.0.0.0";

            // Le choix de la voie se fait sur ce que le build a RÉELLEMENT produit, pas sur ce que le
            // csproj déclare : s'il reste des DLL à côté de l'assembly (hors bibliothèques fournies
            // par Dataverse), elles doivent voyager, et seul un plugin package sait les emporter —
            // ILMerge n'est pas supporté. Sans dépendance, on garde la voie assembly, éprouvée.
            var dependencies = PluginPackageBuilder.FindDependencies(assemblyPath);

            PluginDeployResult result;
            if (dependencies.Count > 0)
            {
                // Dataverse impose le préfixe de l'éditeur sur le nom unique d'un plugin package
                // (« uniquename for component PluginPackage must start with a valid customization
                // prefix », constaté sur env-test2 le 28/07) — même règle que pour les colonnes
                // (invariant I8). Le préfixe vient de l'éditeur de la FIX, jamais de l'appelant.
                var uniqueName = $"{await ResolvePrefixAsync(run, cancellationToken)}_{assemblyName}";
                var package = PluginPackageBuilder.Build(uniqueName, version, assemblyPath, dependencies);
                var registered = await _dataverse.RegisterPluginPackageAsync(
                    new DataversePluginPackageSpec(uniqueName, package, version, pluginTypeNames), cancellationToken);

                await AddToFixAsync(run, registered.AssemblyId, registered.PluginTypeIds.Values, cancellationToken);

                result = new PluginDeployResult(
                    true, projectPath, registered.AssemblyId, registered.PluginTypeIds.Keys.ToList(),
                    $"Plug-in package '{assemblyName}' v{version} deployed with {dependencies.Count} dependency(ies) "
                    + $"({string.Join(", ", dependencies.Select(Path.GetFileName))}) and "
                    + $"{registered.PluginTypeIds.Count} plugin type(s).");
            }
            else
            {
                var content = await File.ReadAllBytesAsync(assemblyPath, cancellationToken);
                var registration = await _dataverse.RegisterPluginAssemblyAsync(
                    new DataversePluginAssemblySpec(assemblyName, content, version, pluginTypeNames), cancellationToken);

                await AddToFixAsync(run, registration.AssemblyId, registration.PluginTypeIds.Values, cancellationToken);

                result = new PluginDeployResult(
                    true, projectPath, registration.AssemblyId, registration.PluginTypeIds.Keys.ToList(),
                    $"Assembly '{assemblyName}' v{version} registered with {registration.PluginTypeIds.Count} plugin type(s).");
            }

            await JournalAsync(run, ActionOutcome.Success, result, cancellationToken);
            await _usage.RecordAsync(UsageKind.JobMinutes, 1, "minute", run.Id, run.WorkItemId,
                """{"job":"deploy_plugin"}""", cancellationToken);
            return result;
        }
        catch (Exception ex) when (ex is PluginPipelineException or DataverseGatewayException)
        {
            await JournalAsync(run, ActionOutcome.Refused, new { projectPath, reason = ex.Message }, cancellationToken);
            await _usage.RecordAsync(UsageKind.JobMinutes, 1, "minute", run.Id, run.WorkItemId,
                """{"job":"deploy_plugin","outcome":"refused"}""", cancellationToken);
            throw;
        }
    }

    public async Task<PluginDeployResult> RegisterFromArtifactAsync(
        Guid runId,
        string artifactRef,
        IReadOnlyList<string> pluginTypeNames,
        CancellationToken cancellationToken = default)
    {
        var run = await _runs.GetAsync(runId, cancellationToken) ?? throw new RunNotFoundException(runId);
        ArgumentException.ThrowIfNullOrWhiteSpace(artifactRef);
        if (pluginTypeNames.Count == 0)
        {
            throw new PluginPipelineException(
                "At least one plugin type name is required (namespace.Class, as scaffolded).");
        }

        if (_artifacts is null)
        {
            throw new PluginPipelineException(
                "No artifact store is configured: a pre-built plugin cannot be read.");
        }

        try
        {
            byte[] content;
            try
            {
                await using var stream = await _artifacts.OpenReadAsync(artifactRef, cancellationToken);
                using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer, cancellationToken);
                content = buffer.ToArray();
            }
            catch (FileNotFoundException)
            {
                throw new PluginPipelineException($"Artifact '{artifactRef}' was not found.");
            }

            var name = Path.GetFileNameWithoutExtension(artifactRef);
            var version = "1.0.0.0";

            // Reconnaissance au CONTENU, pas à l'extension : un artefact renommé ne doit pas
            // changer la façon dont on le pose. « PK » = archive zip, donc plugin package ;
            // « MZ » = assembly .NET seul.
            var isPackage = content.Length > 1 && content[0] == 'P' && content[1] == 'K';

            var result = isPackage
                ? await RegisterPackageAsync(run, name, version, content, pluginTypeNames, artifactRef, cancellationToken)
                : await RegisterAssemblyAsync(run, name, version, content, pluginTypeNames, artifactRef, cancellationToken);

            await JournalAsync(run, ActionOutcome.Success, result, cancellationToken);
            await _usage.RecordAsync(UsageKind.WriteToolCall, 1, "call", run.Id, run.WorkItemId,
                """{"tool":"upsert_plugin_assembly"}""", cancellationToken);
            return result;
        }
        catch (Exception ex) when (ex is PluginPipelineException or DataverseGatewayException)
        {
            await JournalAsync(run, ActionOutcome.Refused, new { artifactRef, reason = ex.Message }, cancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            await ActionLogFailure.RecordAsync(_journal, _usage, run, "upsert_plugin_assembly", ex);
            throw;
        }
    }

    private async Task<PluginDeployResult> RegisterPackageAsync(
        Run run, string name, string version, byte[] content,
        IReadOnlyList<string> pluginTypeNames, string source, CancellationToken cancellationToken)
    {
        // Le paquet arrive déjà construit : on ne le reconstruit pas, mais son nom unique doit
        // porter le préfixe de l'éditeur — Dataverse le refuse sinon (constaté le 28/07).
        var prefix = await ResolvePrefixAsync(run, cancellationToken);
        var uniqueName = name.StartsWith($"{prefix}_", StringComparison.OrdinalIgnoreCase) ? name : $"{prefix}_{name}";

        var registered = await _dataverse.RegisterPluginPackageAsync(
            new DataversePluginPackageSpec(uniqueName, content, version, pluginTypeNames), cancellationToken);

        await AddToFixAsync(run, registered.AssemblyId, registered.PluginTypeIds.Values, cancellationToken);

        return new PluginDeployResult(
            true, source, registered.AssemblyId, registered.PluginTypeIds.Keys.ToList(),
            $"Plug-in package '{uniqueName}' deployed from artifact with {registered.PluginTypeIds.Count} plugin type(s).",
            await SchemaWarningAsync(run, content, cancellationToken));
    }

    private async Task<PluginDeployResult> RegisterAssemblyAsync(
        Run run, string name, string version, byte[] content,
        IReadOnlyList<string> pluginTypeNames, string source, CancellationToken cancellationToken)
    {
        var registration = await _dataverse.RegisterPluginAssemblyAsync(
            new DataversePluginAssemblySpec(name, content, version, pluginTypeNames), cancellationToken);

        await AddToFixAsync(run, registration.AssemblyId, registration.PluginTypeIds.Values, cancellationToken);

        return new PluginDeployResult(
            true, source, registration.AssemblyId, registration.PluginTypeIds.Keys.ToList(),
            $"Assembly '{name}' registered from artifact with {registration.PluginTypeIds.Count} plugin type(s).",
            await SchemaWarningAsync(run, content, cancellationToken));
    }

    /// <summary>
    /// Fait voyager l'assembly et ses types de plugin <b>avec</b> la FIX.
    ///
    /// <para><b>Le défaut que ceci ferme</b>, constaté le 03/08/2026 en jouant T5 : seule l'étape
    /// était ajoutée à la FIX. La solution partait donc avec deux étapes qui désignent un type de
    /// plugin absent — et un import chez le client aurait échoué, faute de l'assembly.</para>
    ///
    /// <para><b>Pourquoi le contrôle disait quand même « prêt ».</b> `check_missing_dependencies`
    /// ne bloque que sur ce que le run a <i>touché</i> (ADR-017), et « touché » se lit dans le
    /// journal, où l'identifiant de l'assembly n'était jamais consigné. Le composant créé par le
    /// ticket était donc classé « préexistant » — vrai dans l'environnement de dev où on venait
    /// de le poser, faux partout ailleurs. Le Solution Checker, lui, le disait ; en Medium non
    /// bloquant, au milieu de lignes qu'ADR-017 apprend justement à ignorer.</para>
    ///
    /// <para>Seule l'assembly est ajoutée : ses types voyagent avec elle. Les ajouter séparément
    /// est refusé par la plateforme, et inutile — mesuré le 03/08/2026, les deux lignes de
    /// dépendance sur le type disparaissent du rapport dès que l'assembly est dans la FIX. Leurs
    /// identifiants restent journalisés : c'est par là que le contrôle de dépendances sait ce que
    /// le run a créé.</para>
    /// </summary>
    /// <summary>
    /// « Ce code peut-il tourner ICI ? » (#84) — la question que la chaine ne posait nulle part.
    ///
    /// <para>Le controle vit apres l'enregistrement et n'echoue jamais : l'assembly est deja en
    /// place, et une panne de l'index de metadonnees ne doit pas transformer un avertissement en
    /// perte de deploiement. Ce qu'il rend est journalise avec le reste du resultat.</para>
    /// </summary>
    private async Task<string?> SchemaWarningAsync(Run run, byte[] content, CancellationToken cancellationToken)
    {
        if (_schema is null)
        {
            return null;
        }

        try
        {
            var inconnus = await _schema.UnknownReferencesAsync(content, cancellationToken);
            return inconnus.Count == 0 ? null : SchemaReferenceChecker.Warning(inconnus);
        }
        // Lecture « au mieux » : une absence rend null, ce qui est une réponse légitime. Une
        // annulation, non — elle se propage plutôt que de se déguiser en « rien trouvé ».
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private async Task AddToFixAsync(
        Run run, Guid assemblyId, IEnumerable<Guid> pluginTypeIds, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(run.FixSolutionUniqueName))
        {
            return;
        }

        var fix = run.FixSolutionUniqueName!;
        await _dataverse.AddSolutionComponentAsync(
            fix, ComponentTypeMap.ToCode("pluginassembly"), assemblyId, false, false, cancellationToken);

        // Les types ne s'ajoutent pas separement : ils voyagent AVEC l'assembly. Verifie le
        // 03/08/2026 — apres le seul ajout ci-dessus, les lignes de dependance sur le type ont
        // disparu du rapport, et l'ajout direct est refuse par la plateforme.
        var typeIds = pluginTypeIds.ToList();

        // Cette trace est due a double titre. C'est une ecriture, donc I5 la reclame. Et c'est le
        // journal que `check_missing_dependencies` relit pour savoir ce que le run a touche : les
        // identifiants des types n'y figuraient nulle part — le resultat ne porte que leurs NOMS —
        // et un composant cree par le ticket etait donc classe « preexistant ». Vrai dans
        // l'environnement de dev ou on venait de le poser ; faux dans celui du client.
        await _journal.AppendAsync(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = "add_plugin_to_fix",
            Outcome = ActionOutcome.Success,
            PayloadJson = JsonSerializer.Serialize(new { fix, assemblyId, pluginTypeIds = typeIds }),
        }, cancellationToken);
    }

    /// <summary>
    /// Préfixe de personnalisation de l'éditeur de la FIX du run. Un run sans solution FIX ne peut
    /// pas déployer de paquet : le préfixe n'aurait aucune source légitime, et l'inventer
    /// contournerait la liste blanche d'éditeurs (invariant I8).
    /// </summary>
    private async Task<string> ResolvePrefixAsync(Run run, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(run.FixSolutionUniqueName))
        {
            throw new PluginPipelineException(
                "This plugin has dependencies: it is deployed as a plugin package, whose name must "
                + "carry the publisher prefix. Create the run's FIX solution first "
                + "(create_fix_solution).");
        }

        var publisher = await _dataverse.GetSolutionPublisherAsync(run.FixSolutionUniqueName!, cancellationToken);
        return publisher.Prefix.ToLowerInvariant();
    }

    private static string Tail(string output, int maxChars) =>
        output.Length <= maxChars ? output : "…\n" + output[^maxChars..];

    private Task JournalAsync(Run run, ActionOutcome outcome, object payload, CancellationToken cancellationToken) =>
        _journal.AppendAsync(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = "deploy_plugin",
            Outcome = outcome,
            PayloadJson = JsonSerializer.Serialize(payload),
        }, cancellationToken);
}
