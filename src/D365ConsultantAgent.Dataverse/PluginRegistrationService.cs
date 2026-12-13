using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Dataverse;

/// <summary>
/// Plugin step registration (F-502). Two rules are CODED, not prompted (proposition #11,
/// Learn-verified): an Update step must declare its filtering attributes — otherwise it fires
/// on every column change and becomes a performance and recursion hazard — and those columns
/// must exist on the table. The registered step joins the run's FIX (segmented, I4).
/// </summary>
public sealed class PluginRegistrationService : IPluginRegistrationService
{
    private static readonly IReadOnlyDictionary<string, int> Stages = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["PreValidation"] = 10,
        ["PreOperation"] = 20,
        ["PostOperation"] = 40,
    };

    private const int PreValidation = 10;
    private const int PostOperation = 40;

    private static readonly IReadOnlyDictionary<string, int> Modes = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["Synchronous"] = 0,
        ["Asynchronous"] = 1,
    };

    /// <summary>Messages whose steps must be narrowed by filtering attributes.</summary>
    private static readonly IReadOnlySet<string> FilteredMessages =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Update" };

    private readonly IRunLifecycleService _runs;
    private readonly IDataverseGateway _dataverse;
    private readonly IActionLogStore _journal;
    private readonly IUsageRecorder _usage;

    public PluginRegistrationService(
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

    public async Task<PluginStepResult> RegisterStepAsync(
        Guid runId, RegisterStepInput input, CancellationToken cancellationToken = default)
    {
        var run = await _runs.GetAsync(runId, cancellationToken) ?? throw new RunNotFoundException(runId);
        var fix = run.FixSolutionUniqueName
            ?? throw new InvalidOperationException($"Run '{runId}' has no FIX solution yet: call create_fix_solution first.");

        var table = input.TableLogicalName.ToLowerInvariant();
        try
        {
            if (!Stages.TryGetValue(input.Stage, out var stage))
            {
                throw new PluginPipelineException(
                    $"Unknown stage '{input.Stage}'. Supported: {string.Join(", ", Stages.Keys)}.");
            }

            if (!Modes.TryGetValue(input.Mode, out var mode))
            {
                throw new PluginPipelineException(
                    $"Unknown mode '{input.Mode}'. Supported: {string.Join(", ", Modes.Keys)}.");
            }

            // Le nom de la classe EST l'enregistrement (convention du 03/08/2026) : une classe
            // nommee PostUpdate ne peut pas etre branchee sur un Create, ni en PreOperation. C'est
            // tout le benefice de la structure — l'enregistrement se lit dans l'arbre du code — et
            // il ne vaut que si rien ne peut le contredire, d'ou ce refus en code plutot qu'une
            // note dans une documentation.
            //
            // Les classes hors convention ne sont PAS contraintes : une TMA reprend des assemblies
            // existantes, aux noms libres, et les refuser rendrait D365ConsultantAgent inutilisable sur du
            // patrimoine.
            var attendu = PluginStepNaming.Parse(input.PluginTypeName);
            if (attendu is { } convention)
            {
                if (!convention.Message.Equals(input.Message, StringComparison.OrdinalIgnoreCase)
                    || !convention.Stage.Equals(input.Stage, StringComparison.OrdinalIgnoreCase))
                {
                    throw new PluginPipelineException(
                        $"Class '{input.PluginTypeName.Split('.')[^1]}' means {convention.Message} / "
                        + $"{convention.Stage}, but the registration asks for {input.Message} / {input.Stage}. "
                        + "A step class name IS its registration: fix one or the other, otherwise the "
                        + "code says one thing and the platform does another.");
                }
            }

            var filtering = input.FilteringAttributes?.Select(a => a.ToLowerInvariant()).Distinct().ToList() ?? [];
            if (FilteredMessages.Contains(input.Message) && filtering.Count == 0)
            {
                throw new PluginPipelineException(
                    $"An '{input.Message}' step must declare its filtering attributes: without them the plugin runs on "
                    + "every column change (performance and recursion hazard — Microsoft best practice, coded rule).");
            }

            if (filtering.Count > 0)
            {
                var metadata = await _dataverse.GetTableInfoAsync(table, cancellationToken);
                var known = metadata.AttributeNames.Select(a => a.ToLowerInvariant()).ToHashSet();
                var unknown = filtering.Where(a => !known.Contains(a)).ToList();
                if (unknown.Count > 0)
                {
                    throw new PluginPipelineException(
                        $"Filtering attribute(s) {string.Join(", ", unknown)} do not exist on table '{table}'.");
                }
            }

            var images = await ResolveImagesAsync(input, table, stage, cancellationToken);

            var stepName = input.StepName
                ?? $"{input.PluginTypeName}: {input.Message} of {table}";
            var stepId = await _dataverse.RegisterPluginStepAsync(new DataversePluginStepSpec(
                stepName, input.PluginTypeName, input.Message, table, stage, mode, filtering, images), cancellationToken);

            await _dataverse.AddSolutionComponentAsync(
                fix, ComponentTypeMap.ToCode("pluginstep"), stepId, false, false, cancellationToken);

            var result = new PluginStepResult(
                stepName, stepId, input.PluginTypeName, input.Message, table, input.Stage, input.Mode, filtering,
                input.Images);
            await JournalAsync(run, ActionOutcome.Success, result, cancellationToken);
            await RecordUsageAsync(run, "success", cancellationToken);
            return result;
        }
        catch (Exception ex) when (ex is PluginPipelineException or DataverseGatewayException or ArgumentException)
        {
            await JournalAsync(run, ActionOutcome.Refused, new { table, reason = ex.Message }, cancellationToken);
            await RecordUsageAsync(run, "refused", cancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            await ActionLogFailure.RecordAsync(_journal, _usage, run, "register_step", ex);
            throw;
        }
    }

    /// <summary>
    /// Traduit les images demandées, en refusant d'avance celles qui ne peuvent pas exister.
    ///
    /// <para>Ces règles ne sont pas du zèle. Dataverse accepte certaines combinaisons impossibles
    /// et rend simplement une image <b>vide</b> à l'exécution : le plugin part alors sur des données
    /// absentes, sans la moindre erreur. Encore un succès apparent pour un résultat faux — mieux
    /// vaut refuser ici, où le message peut expliquer <i>pourquoi</i> c'est impossible.</para>
    /// </summary>
    private async Task<IReadOnlyList<DataversePluginStepImage>?> ResolveImagesAsync(
        RegisterStepInput input, string table, int stage, CancellationToken cancellationToken)
    {
        if (input.Images is not { Count: > 0 })
        {
            return null;
        }

        var demandes = new List<DataversePluginStepImage>();
        foreach (var image in input.Images)
        {
            if (string.IsNullOrWhiteSpace(image.Alias))
            {
                throw new PluginPipelineException(
                    "An image needs an alias: that is the name the plugin reads it under "
                    + "(context.PreEntityImages[...]).");
            }

            var pre = image.Type.Equals("PreImage", StringComparison.OrdinalIgnoreCase);
            if (!pre && !image.Type.Equals("PostImage", StringComparison.OrdinalIgnoreCase))
            {
                throw new PluginPipelineException(
                    $"Unknown image type '{image.Type}'. Expected: PreImage or PostImage.");
            }

            if (pre && input.Message.Equals("Create", StringComparison.OrdinalIgnoreCase))
            {
                throw new PluginPipelineException(
                    "A PreImage makes no sense on Create: the row does not exist yet before the operation.");
            }

            if (!pre && input.Message.Equals("Delete", StringComparison.OrdinalIgnoreCase))
            {
                throw new PluginPipelineException(
                    "A PostImage makes no sense on Delete: the row no longer exists after the "
                    + "operation. A PreImage is what you need here — it carries the values of the "
                    + "deleted row.");
            }

            if (!pre && stage != PostOperation)
            {
                throw new PluginPipelineException(
                    "A PostImage is only available in PostOperation: before the operation, the "
                    + "'after' state does not exist yet. Move the step to PostOperation, or ask for a "
                    + "PreImage.");
            }

            if (stage == PreValidation)
            {
                throw new PluginPipelineException(
                    "No image is available in PreValidation: that stage runs outside the "
                    + "transaction, before the platform has built the images.");
            }

            var attributs = image.Attributes?.Select(a => a.ToLowerInvariant()).Distinct().ToList() ?? [];
            if (attributs.Count > 0)
            {
                var metadata = await _dataverse.GetTableInfoAsync(table, cancellationToken);
                var connues = metadata.AttributeNames.Select(a => a.ToLowerInvariant()).ToHashSet();
                var inconnues = attributs.Where(a => !connues.Contains(a)).ToList();
                if (inconnues.Count > 0)
                {
                    throw new PluginPipelineException(
                        $"Image column(s) {string.Join(", ", inconnues)} do not exist on table '{table}'. "
                        + "An image naming a missing column comes back empty at run time, with no error.");
                }
            }

            demandes.Add(new DataversePluginStepImage(image.Alias.Trim(), pre, attributs));
        }

        return demandes;
    }

    public Task<PluginStepChangeResult> DisableStepAsync(
        Guid runId, string stepName, bool disable, CancellationToken cancellationToken = default) =>
        ChangeStepAsync(runId, disable ? "disable_step" : "enable_step", stepName, async (fix, stepId) =>
        {
            await _dataverse.SetPluginStepStateAsync(stepId, disable, cancellationToken);
            // The (dis)abled state is a property of the step: carry it in the FIX so it travels to REL.
            await _dataverse.AddSolutionComponentAsync(
                fix, ComponentTypeMap.ToCode("pluginstep"), stepId, false, false, cancellationToken);
        }, cancellationToken);

    public Task<PluginStepChangeResult> RemoveStepAsync(
        Guid runId, string stepName, CancellationToken cancellationToken = default) =>
        ChangeStepAsync(runId, "remove_step", stepName, (_, stepId) =>
            _dataverse.DeletePluginStepAsync(stepId, cancellationToken), cancellationToken);

    private async Task<PluginStepChangeResult> ChangeStepAsync(
        Guid runId, string tool, string stepName, Func<string, Guid, Task> apply, CancellationToken cancellationToken)
    {
        var run = await _runs.GetAsync(runId, cancellationToken) ?? throw new RunNotFoundException(runId);
        var fix = run.FixSolutionUniqueName
            ?? throw new InvalidOperationException($"Run '{runId}' has no FIX solution yet: call create_fix_solution first.");

        try
        {
            var stepId = await _dataverse.FindPluginStepAsync(stepName, cancellationToken)
                ?? throw new PluginPipelineException($"Plugin step '{stepName}' does not exist in the environment.");

            await apply(fix, stepId);

            var result = new PluginStepChangeResult(stepName, stepId, tool);
            await JournalAsync(run, tool, ActionOutcome.Success, result, cancellationToken);
            await RecordUsageAsync(run, tool, "success", cancellationToken);
            return result;
        }
        catch (Exception ex) when (ex is PluginPipelineException or DataverseGatewayException or ArgumentException)
        {
            await JournalAsync(run, tool, ActionOutcome.Refused, new { stepName, reason = ex.Message }, cancellationToken);
            await RecordUsageAsync(run, tool, "refused", cancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            await ActionLogFailure.RecordAsync(_journal, _usage, run, tool, ex);
            throw;
        }
    }

    private Task JournalAsync(Run run, ActionOutcome outcome, object payload, CancellationToken cancellationToken) =>
        JournalAsync(run, "register_step", outcome, payload, cancellationToken);

    private Task JournalAsync(Run run, string tool, ActionOutcome outcome, object payload, CancellationToken cancellationToken) =>
        _journal.AppendAsync(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = tool,
            Outcome = outcome,
            PayloadJson = JsonSerializer.Serialize(payload),
        }, cancellationToken);

    private Task RecordUsageAsync(Run run, string outcome, CancellationToken cancellationToken) =>
        RecordUsageAsync(run, "register_step", outcome, cancellationToken);

    private Task RecordUsageAsync(Run run, string tool, string outcome, CancellationToken cancellationToken) =>
        _usage.RecordAsync(UsageKind.WriteToolCall, 1, "call", run.Id, run.WorkItemId,
            $$"""{"tool":"{{tool}}","outcome":"{{outcome}}"}""", cancellationToken);
}
