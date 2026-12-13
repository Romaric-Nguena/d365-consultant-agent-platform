using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Dataverse;

public sealed class FixComponentService : IFixComponentService
{
    private readonly IRunLifecycleService _runs;
    private readonly IDataverseGateway _dataverse;
    private readonly IActionLogStore _journal;
    private readonly IUsageRecorder _usage;

    public FixComponentService(
        IRunLifecycleService runs,
        IDataverseGateway dataverse,
        IActionLogStore journal,
        IUsageRecorder usage)
    {
        _runs = runs;
        _dataverse = dataverse;
        _journal = journal;
        _usage = usage;
    }

    public async Task<ComponentOperationResult> AddComponentAsync(
        Guid runId, string componentType, Guid componentId,
        bool? includeSubcomponents = null, CancellationToken cancellationToken = default)
    {
        var (run, solution) = await ResolveAsync(runId, cancellationToken);
        var code = ComponentTypeMap.ToCode(componentType);

        try
        {
            // Invariant I4, coded: dependencies are never pulled in bulk, and an EXISTING table
            // joins segmented — never its whole content, or the client's model comes with it.
            // DoNotIncludeSubcomponents is only valid on entity roots.
            //
            // #132 — mais une table que CE RUN a créée est l'autre cas, et il est inverse : tout ce
            // qui est sous cette racine (ses formulaires, ses vues) vient d'être créé par le ticket
            // et doit partir avec elle. Segmenter là livrait une solution qui, importée ailleurs,
            // donne une table SANS formulaire ni vue — constaté le 22/08 sur le ticket 209, où
            // l'agent a réajouté la table après un `create_table` expiré et a, sans le savoir,
            // rétrogradé son appartenance de complète à segmentée.
            //
            // On ne devine pas laquelle des deux : le journal du run le sait.
            // #138 : la reponse explicite l'emporte, parce qu'il existe un cas ou le journal ne
            // PEUT pas trancher — un `create_table` expire cote client journalise un echec sans
            // identifiant de metadonnee, donc plus rien ne rattache la table a ce run. C'est
            // precisement le cas qui a produit #132, et mon correctif ne savait pas le voir.
            var creeeIci = code == 1
                && (includeSubcomponents ?? await TableCreeeParCeRunAsync(run, componentId, cancellationToken));

            await _dataverse.AddSolutionComponentAsync(
                solution,
                code,
                componentId,
                addRequiredComponents: false,
                doNotIncludeSubcomponents: code == 1 && !creeeIci,
                cancellationToken);

            var result = new ComponentOperationResult(
                solution, componentType.ToLowerInvariant(), componentId, creeeIci ? "add-complete" : "add");
            await JournalAsync(run, "add_component_segmented", result, cancellationToken);
            return result;
        }
        catch (Exception ex)
        {
            await ActionLogFailure.RecordAsync(_journal, _usage, run, "add_component_segmented", ex);
            throw;
        }
    }

    public async Task<ComponentOperationResult> RemoveComponentAsync(
        Guid runId, string componentType, Guid componentId, CancellationToken cancellationToken = default)
    {
        var (run, solution) = await ResolveAsync(runId, cancellationToken);
        var code = ComponentTypeMap.ToCode(componentType);

        try
        {
            await _dataverse.RemoveSolutionComponentAsync(solution, code, componentId, cancellationToken);

            var result = new ComponentOperationResult(solution, componentType.ToLowerInvariant(), componentId, "remove");
            await JournalAsync(run, "remove_component", result, cancellationToken);
            return result;
        }
        catch (Exception ex)
        {
            await ActionLogFailure.RecordAsync(_journal, _usage, run, "remove_component", ex);
            throw;
        }
    }

    public async Task<MissingDependencyReport> CheckMissingDependenciesAsync(
        Guid runId, CancellationToken cancellationToken = default)
    {
        var (_, solution) = await ResolveAsync(runId, cancellationToken);

        // Reporting raw platform output made the gate unusable: any Money column, owner lookup or
        // system relationship produced an endless cascade of out-of-the-box components that a client
        // FIX must never carry. Only the client's own components are blockers — see
        // MissingDependencyReport.
        var reported = (await _dataverse.RetrieveMissingDependenciesAsync(solution, cancellationToken))
            .Select(d => (Owned: d.RequiredComponentIsManaged, Info: new MissingDependencyInfo(
                ComponentTypeMap.ToName(d.RequiredComponentType),
                d.RequiredComponentId,
                ComponentTypeMap.ToName(d.DependentComponentType),
                d.DependentComponentId,
                d.RequiredComponentIsManaged ? d.RequiredComponentSolution : null)))
            .ToList();

        // Une ligne ou le requis EST le dependant ne designe aucune action possible : ajouter le
        // composant ne la fait pas disparaitre (verifie le 29/07/2026 sur la FIX de T2, la ligne
        // persistait apres l'ajout). Et elle n'empeche rien : l'export de cette meme FIX a reussi.
        // La compter comme bloquante fabriquait un verrou qu'aucun geste n'ouvre — l'agent aurait
        // boucle, puis renonce a une livraison qui etait prete.
        var selfReferencing = reported
            .Where(r => r.Info.RequiredComponentId == r.Info.DependentComponentId
                        && r.Info.RequiredComponentType == r.Info.DependentComponentType)
            .Select(r => r.Info)
            .ToList();

        var actionable = reported
            .Where(r => !selfReferencing.Contains(r.Info))
            .ToList();

        // ADR-017 (#53) — une FIX embarque ce que le ticket **cree ou modifie**, jamais ce qu'elle
        // se contente de referencer.
        //
        // Constat du 30/07/2026 : apres un `patch_form`, le controle reclamait les cinq colonnes
        // affichees par le formulaire, dont aucune n'appartenait au ticket. Les ajouter en reveillait
        // six autres — table liee, relation de calcul du rollup, jeu d'options — soit tout le modele
        // dans une FIX censee etre **segmentee**, ce que l'invariant I4 interdit. Le Solution Checker,
        // lui, exportait la meme solution et classait ces lignes en Medium non bloquant.
        //
        // Le journal du run sait ce que le run a touche : chaque tool d'ecriture y consigne le
        // `MetadataId` de son composant. C'est ce qui permet de separer un **defaut d'empaquetage**
        // — un composant cree ici et oublie dans la FIX — d'une simple reference a l'existant, qui
        // est deja chez le client et n'a aucune raison de voyager.
        var touched = await ComponentsTouchedByRunAsync(runId, cancellationToken);

        var clientOwned = actionable.Where(r => !r.Owned).Select(r => r.Info).ToList();
        var blocking = clientOwned.Where(i => touched.Contains(i.RequiredComponentId)).ToList();
        var preexisting = clientOwned.Where(i => !touched.Contains(i.RequiredComponentId)).ToList();
        var provided = actionable.Where(r => r.Owned).Select(r => r.Info).ToList();

        // #52 — nommer avant de rendre. Un rapport de GUID ne ralentit pas seulement le
        // consultant : mesure sur l'agent lui-meme le 29/07/2026, il l'a conduit a DEDUIRE
        // l'identite d'un composant et a l'annoncer comme une lecture. Un rapport illisible
        // fabrique des affirmations non fondees.
        var noms = await NommerAsync(
            [.. blocking, .. provided, .. selfReferencing, .. preexisting], cancellationToken);

        return new MissingDependencyReport(
            solution,
            blocking.Count == 0,
            [.. blocking.Select(i => Nommer(i, noms))],
            [.. provided.Select(i => Nommer(i, noms))],
            [.. selfReferencing.Select(i => Nommer(i, noms))],
            [.. preexisting.Select(i => Nommer(i, noms))]);
    }

    /// <summary>
    /// Demande a la plateforme le nom de chaque composant cite par le rapport (#52). Meilleur
    /// effort : ce qu'on ne sait pas nommer reste un identifiant, et le controle aboutit quand meme.
    /// </summary>
    private async Task<IReadOnlyDictionary<Guid, DataverseComponentName>> NommerAsync(
        IReadOnlyList<MissingDependencyInfo> lignes, CancellationToken cancellationToken)
    {
        if (lignes.Count == 0)
        {
            return new Dictionary<Guid, DataverseComponentName>();
        }

        var demandes = lignes
            .SelectMany(l => new[]
            {
                new DataverseComponentRef(l.RequiredComponentType, l.RequiredComponentId),
                new DataverseComponentRef(l.DependentComponentType, l.DependentComponentId),
            })
            .DistinctBy(r => r.ComponentId)
            .ToList();

        try
        {
            return await _dataverse.ResolveComponentNamesAsync(demandes, cancellationToken);
        }
        // Résolution de noms « au mieux » : une plateforme muette dégrade en liste vide, elle ne
        // fait pas échouer l'appelant. L'annulation, elle, reste propagée — rendre « aucun nom
        // trouvé » alors que l'appelant a raccroché serait une réponse inventée.
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new Dictionary<Guid, DataverseComponentName>();
        }
    }

    private static MissingDependencyInfo Nommer(
        MissingDependencyInfo ligne, IReadOnlyDictionary<Guid, DataverseComponentName> noms)
    {
        noms.TryGetValue(ligne.RequiredComponentId, out var requis);
        noms.TryGetValue(ligne.DependentComponentId, out var dependant);

        return ligne with
        {
            RequiredName = requis?.LogicalName,
            RequiredDisplayName = requis?.DisplayName,
            DependentName = dependant?.LogicalName,
        };
    }

    /// <summary>
    /// Identifiants des composants que ce run a ecrits, lus dans son propre journal.
    ///
    /// <para>Volontairement large : on ramasse tout GUID present dans les charges utiles plutot que
    /// de connaitre la forme de chacune. Un identifiant de trop ne fait que **rendre un blocage plus
    /// strict** — le sens sur de l'erreur — la ou en manquer un laisserait passer une FIX incomplete.</para>
    /// </summary>
    private async Task<HashSet<Guid>> ComponentsTouchedByRunAsync(Guid runId, CancellationToken cancellationToken)
    {
        var entries = await _journal.GetByRunAsync(runId, cancellationToken);
        var identifiants = new HashSet<Guid>();

        foreach (var entry in entries.Where(e => e.Outcome == ActionOutcome.Success && e.PayloadJson is not null))
        {
            foreach (System.Text.RegularExpressions.Match trouve in GuidPattern.Matches(entry.PayloadJson!))
            {
                if (Guid.TryParse(trouve.Value, out var id))
                {
                    identifiants.Add(id);
                }
            }
        }

        return identifiants;
    }

    private static readonly System.Text.RegularExpressions.Regex GuidPattern = new(
        @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}",
        System.Text.RegularExpressions.RegexOptions.Compiled);

    private async Task<(Run Run, string Solution)> ResolveAsync(Guid runId, CancellationToken cancellationToken)
    {
        var run = await _runs.GetAsync(runId, cancellationToken)
            ?? throw new RunNotFoundException(runId);

        if (string.IsNullOrWhiteSpace(run.FixSolutionUniqueName))
        {
            throw new InvalidOperationException(
                $"Run '{runId}' has no FIX solution yet: call create_fix_solution first.");
        }

        return (run, run.FixSolutionUniqueName);
    }

    /// <summary>
    /// Cette table a-t-elle été créée par <b>ce run</b> ? (#132)
    ///
    /// <para>Le journal est la source : un <c>create_table</c> réussi y porte le
    /// <c>MetadataId</c> de la table. C'est la seule façon de distinguer « notre table, dont les
    /// sous-composants sont notre travail » de « la table du client, dont on ne veut rien
    /// embarquer » — et cette distinction décide si la solution est importable ailleurs.</para>
    ///
    /// <para>En cas de doute, on répond <c>false</c> : segmenter à tort produit une solution
    /// incomplète, qu'on voit ; embarquer à tort le modèle d'un client produit une solution qui
    /// écrase, qu'on ne voit pas.</para>
    /// </summary>
    private async Task<bool> TableCreeeParCeRunAsync(Run run, Guid componentId, CancellationToken cancellationToken)
    {
        var journal = await _journal.GetByRunAsync(run.Id, cancellationToken);

        return journal.Any(entree =>
            entree.ToolName == "create_table"
            && entree.Outcome == ActionOutcome.Success
            && LireMetadataId(entree.PayloadJson) == componentId);
    }

    private static Guid? LireMetadataId(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            foreach (var propriete in document.RootElement.EnumerateObject())
            {
                if (propriete.NameEquals("MetadataId")
                    && propriete.Value.ValueKind == JsonValueKind.String
                    && Guid.TryParse(propriete.Value.GetString(), out var id))
                {
                    return id;
                }
            }
        }
        catch (JsonException)
        {
            // Une entrée illisible n'est pas une preuve de création : on retombe sur la segmentation.
        }

        return null;
    }

    private async Task JournalAsync(Run run, string toolName, ComponentOperationResult result, CancellationToken cancellationToken)
    {
        await _journal.AppendAsync(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = toolName,
            Outcome = ActionOutcome.Success,
            PayloadJson = JsonSerializer.Serialize(result),
        }, cancellationToken);

        await _usage.RecordAsync(
            UsageKind.WriteToolCall,
            1,
            "call",
            run.Id,
            run.WorkItemId,
            $$"""{"tool":"{{toolName}}","outcome":"success"}""",
            cancellationToken);
    }
}
