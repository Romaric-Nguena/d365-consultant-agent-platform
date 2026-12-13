using System.Text.Json;
using System.Xml.Linq;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Dataverse;

/// <summary>
/// Form read + semantic patch (F-501). Every operation is validated BEFORE any write:
/// managed forms are refused, columns must exist in the table metadata, targets must exist
/// on the form. Operations apply in order on a working copy — a failure anywhere leaves the
/// live form untouched (all-or-nothing). The patched form joins the run's FIX (segmented,
/// I4) and the table is published so the change is visible in the app.
/// </summary>
public sealed class FormService : IFormService
{
    private readonly IRunLifecycleService _runs;
    private readonly IDataverseGateway _dataverse;
    private readonly IActionLogStore _journal;
    private readonly IUsageRecorder _usage;

    public FormService(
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

    public async Task<FormDescriptor> GetFormAsync(
        string tableLogicalName, string? formName = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tableLogicalName);
        var form = await _dataverse.GetFormAsync(tableLogicalName.ToLowerInvariant(), formName, cancellationToken);
        return Describe(form);
    }

    public async Task<FormPatchResult> PatchFormAsync(
        Guid runId, PatchFormInput input, CancellationToken cancellationToken = default)
    {
        var run = await _runs.GetAsync(runId, cancellationToken) ?? throw new RunNotFoundException(runId);
        var fix = run.FixSolutionUniqueName
            ?? throw new InvalidOperationException($"Run '{runId}' has no FIX solution yet: call create_fix_solution first.");

        if (input.Operations.Count == 0)
        {
            throw new ArgumentException("At least one operation is required.");
        }

        var table = input.TableLogicalName.ToLowerInvariant();
        var applied = new List<string>();
        try
        {
            var form = await _dataverse.GetFormAsync(table, input.FormName, cancellationToken);
            if (form.IsManaged)
            {
                throw new InvalidOperationException(
                    $"Form '{form.Name}' is managed: D365ConsultantAgent only patches unmanaged forms (customize it in an unmanaged layer first).");
            }

            // Columns referenced by add_field must exist on the table (metadata check before
            // any write — a phantom column would produce a form that breaks at runtime).
            var newColumns = input.Operations.OfType<AddFieldOperation>().Select(o => o.Column.ToLowerInvariant()).ToList();
            if (newColumns.Count > 0)
            {
                var metadata = await _dataverse.GetTableInfoAsync(table, cancellationToken);
                var known = metadata.AttributeNames.Select(a => a.ToLowerInvariant()).ToHashSet();
                var unknown = newColumns.Where(c => !known.Contains(c)).ToList();
                if (unknown.Count > 0)
                {
                    throw new FormPatchException(
                        $"Column(s) {string.Join(", ", unknown)} do not exist on table '{table}': create them first.");
                }
            }

            // Working copy: operations apply in order, and any refusal aborts before writing.
            var patched = form.FormXml;
            foreach (var operation in input.Operations)
            {
                patched = FormXmlEngine.Apply(patched, operation);
                applied.Add(Describe(operation));
            }

            await _dataverse.UpdateFormXmlAsync(form.Id, patched, cancellationToken);
            await _dataverse.AddSolutionComponentAsync(fix, ComponentTypeMap.ToCode("form"), form.Id, false, false, cancellationToken);
            await _dataverse.PublishTableAsync(table, cancellationToken);

            var result = new FormPatchResult("patch_form", fix, form.Id, form.Name, applied);
            await JournalAsync(run, ActionOutcome.Success, result, cancellationToken);
            await RecordUsageAsync(run, "success", cancellationToken);
            return result;
        }
        catch (Exception ex) when (ex is FormPatchException or InvalidOperationException or ArgumentException)
        {
            await JournalAsync(run, ActionOutcome.Refused, new { table, reason = ex.Message, applied }, cancellationToken);
            await RecordUsageAsync(run, "refused", cancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            await ActionLogFailure.RecordAsync(_journal, _usage, run, "patch_form", ex);
            throw;
        }
    }

    private static FormDescriptor Describe(DataverseFormInfo form)
    {
        var document = XDocument.Parse(form.FormXml);
        var autres = form.OtherMainForms ?? [];

        // #146 — l'avertissement ne se declenche QUE quand le resultat peut tromper : un formulaire
        // choisi par defaut alors que la table en porte d'autres. Nommer les voisins est le coeur du
        // correctif : c'est ce qui evite de lire un inventaire vide comme « rien sur cette table ».
        var avertissement = form.SelectedByDefault && autres.Count > 0
            ? $"No form name was given, so this is the FIRST main form of '{form.TableLogicalName}' "
              + $"('{form.Name}'), not the only one. The table also carries: {string.Join(", ", autres)}. "
              + "An empty 'Libraries' or 'BoundColumns' here says nothing about those — read them by "
              + "name before concluding the table has no script."
            : null;

        return new FormDescriptor(
            form.Id,
            form.Name,
            form.TableLogicalName,
            form.IsManaged,
            form.FormXml,
            Names(document, "tab"),
            Names(document, "section"),
            FormXmlEngine.BoundColumns(form.FormXml).ToList(),
            document.Descendants("Library")
                .Select(l => (string?)l.Attribute("name") ?? string.Empty)
                .Where(n => n.Length > 0)
                .ToList(),
            form.SelectedByDefault,
            autres,
            avertissement);

        // Addressable keys: name when the element has one, id otherwise (platform-generated
        // forms name neither) — these are exactly what patch_form accepts as targets.
        static List<string> Names(XDocument document, string element) =>
            document.Descendants(element)
                .Select(FormXmlEngine.Identify)
                .Where(n => n.Length > 0)
                .ToList();
    }

    private static string Describe(FormPatchOperation operation) => operation switch
    {
        AddFieldOperation o => $"add_field {o.Column} → section {o.Section}",
        AddTabOperation o => $"add_tab {o.Name} (section {o.SectionName})",
        MoveSectionOperation o => $"move_section {o.Section} → tab {o.TargetTab}",
        SetVisibilityOperation o => $"set_visibility {o.TargetType} {o.Target} = {(o.Visible ? "visible" : "hidden")}",
        AddFormLibraryOperation o => $"add_form_library {o.WebResourceName}",
        BindFormEventOperation o => $"bind_form_event {o.EventName} → {o.LibraryName}.{o.FunctionName}",
        _ => operation.GetType().Name,
    };

    private Task JournalAsync(Run run, ActionOutcome outcome, object payload, CancellationToken cancellationToken) =>
        _journal.AppendAsync(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = "patch_form",
            Outcome = outcome,
            PayloadJson = JsonSerializer.Serialize(payload),
        }, cancellationToken);

    private Task RecordUsageAsync(Run run, string outcome, CancellationToken cancellationToken) =>
        _usage.RecordAsync(UsageKind.WriteToolCall, 1, "call", run.Id, run.WorkItemId,
            $$"""{"tool":"patch_form","outcome":"{{outcome}}"}""", cancellationToken);
}
