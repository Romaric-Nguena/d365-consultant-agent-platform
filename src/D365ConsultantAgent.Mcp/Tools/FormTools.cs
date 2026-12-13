using System.ComponentModel;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

/// <summary>
/// Form tools (F-501). Reading is open; patching is behind the central I2 gate. The agent
/// never sends FormXML — it sends NAMED operations (invariant I3) that the server validates
/// against the table metadata and the live form before applying targeted edits.
/// </summary>
[McpServerToolType]
public sealed class FormTools
{
    private readonly IFormService _forms;

    public FormTools(IFormService forms)
    {
        _forms = forms;
    }

    [McpServerTool(Name = "get_form_xml")]
    [Description("Returns a main form of a table with its FormXML and an inventory of what it already carries: tabs, sections, bound columns, attached JS libraries. Use it before patch_form to name existing targets. WITHOUT formName you get the FIRST main form, which is rarely the only one — 'selectedByDefault' then comes back true, 'otherMainForms' names the siblings, and 'warning' says so. An empty 'libraries' on a form you did not choose proves NOTHING about the table: read the named siblings before concluding no script is wired.")]
    public async Task<FormDescriptor> GetFormAsync(
        [Description("Table logical name (e.g. cts_invoice).")] string table,
        [Description("Form name. Omit ONLY when any main form will do — the first one is returned, and the others are named in the result.")] string? formName = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await _forms.GetFormAsync(table, formName, cancellationToken);
        }
        catch (Exception ex) when (ex is DataverseGatewayException or ArgumentException or FormPatchException)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "patch_form")]
    [Description("Applies semantic operations to a form, in order and all-or-nothing: add_field (existing column → section), add_tab, move_section, set_visibility (tab|section|field), add_form_library (attach a JS web resource), bind_form_event (onload|onsave|onchange → library function). An 'onchange' declared IN THE FORM is REFUSED by default: it binds the handler to the column's control, so the form gains a dependency on that column, removing the field from the tab drops the handler silently, and every new column to watch costs another form patch and another approval. Bind ONE handler on 'onload' and let the script call formContext.getAttribute(...).addOnChange(...) itself — the wiring then lives in versioned code. The form joins the run's FIX and the table is published. Requires an approved plan (runId + planHash).")]
    public async Task<FormPatchResult> PatchFormAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Table logical name (e.g. cts_invoice).")] string table,
        [Description("Operations to apply, in order.")] FormOperationInput[] operations,
        [Description("Form name. Defaults to the first main form of the table.")] string? formName = null,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(runId, out var id))
        {
            throw new McpException($"'{runId}' is not a valid run id (GUID expected).");
        }

        try
        {
            var parsed = operations.Select(ToOperation).ToList();
            return await _forms.PatchFormAsync(id, new PatchFormInput(table, formName, parsed), cancellationToken);
        }
        catch (Exception ex) when (ex is RunNotFoundException
            or FormPatchException
            or InvalidOperationException
            or DataverseGatewayException
            or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }

    private static FormPatchOperation ToOperation(FormOperationInput input) => input.Op.ToLowerInvariant() switch
    {
        "add_field" => new AddFieldOperation(
            Required(input.Column, "column", input.Op),
            Required(input.Section, "section", input.Op),
            input.Label,
            input.Disabled ?? false),
        "add_tab" => new AddTabOperation(
            Required(input.Name, "name", input.Op),
            input.Label,
            input.Section ?? "section_1",
            input.SectionLabel,
            input.Visible ?? true),
        "move_section" => new MoveSectionOperation(
            Required(input.Section, "section", input.Op),
            Required(input.TargetTab, "targetTab", input.Op)),
        "set_visibility" => new SetVisibilityOperation(
            Required(input.TargetType, "targetType", input.Op),
            Required(input.Target, "target", input.Op),
            input.Visible ?? throw new McpException("set_visibility requires 'visible' (true or false).")),
        "add_form_library" => new AddFormLibraryOperation(
            Required(input.WebResourceName, "webResourceName", input.Op)),
        "bind_form_event" => new BindFormEventOperation(
            Required(input.EventName, "eventName", input.Op),
            Required(input.LibraryName, "libraryName", input.Op),
            Required(input.FunctionName, "functionName", input.Op),
            input.Attribute,
            input.Parameters,
            input.PassExecutionContext ?? true,
            input.AllowFormBoundOnChange ?? false),
        _ => throw new McpException(
            $"Unknown operation '{input.Op}'. Supported: add_field, add_tab, move_section, set_visibility, add_form_library, bind_form_event."),
    };

    private static string Required(string? value, string argument, string op) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new McpException($"Operation '{op}' requires '{argument}'.")
            : value;
}

/// <summary>
/// One semantic form operation. Only the fields of the chosen <see cref="Op"/> are read —
/// the server refuses the call when a required one is missing.
/// </summary>
public sealed record FormOperationInput(
    [property: Description("add_field | add_tab | move_section | set_visibility | add_form_library | bind_form_event")] string Op,
    [property: Description("add_field: existing column logical name.")] string? Column = null,
    [property: Description("add_field/move_section: section name. add_tab: name of the section created with the tab.")] string? Section = null,
    [property: Description("add_tab: tab name.")] string? Name = null,
    [property: Description("add_field/add_tab: display label.")] string? Label = null,
    [property: Description("add_tab: label of the section created with the tab.")] string? SectionLabel = null,
    [property: Description("move_section: destination tab name.")] string? TargetTab = null,
    [property: Description("set_visibility: tab | section | field.")] string? TargetType = null,
    [property: Description("set_visibility: name of the tab/section, or column logical name for a field.")] string? Target = null,
    [property: Description("set_visibility/add_tab: visible when true.")] bool? Visible = null,
    [property: Description("add_field: read-only field when true.")] bool? Disabled = null,
    [property: Description("add_form_library: JS web resource name (e.g. cts_/js/invoice_form.js).")] string? WebResourceName = null,
    [property: Description("bind_form_event: onload | onsave | onchange.")] string? EventName = null,
    [property: Description("bind_form_event: attached library name (add it first with add_form_library).")] string? LibraryName = null,
    [property: Description("bind_form_event: JS function to call.")] string? FunctionName = null,
    [property: Description("bind_form_event: column watched by an onchange handler.")] string? Attribute = null,
    [property: Description("bind_form_event: comma-separated parameters passed to the function.")] string? Parameters = null,
    [property: Description("bind_form_event: pass the execution context as first parameter (default true).")] bool? PassExecutionContext = null,
    [property: Description("bind_form_event: allow an onchange declared IN THE FORM. Refused by default — bind one onload handler and let the script call addOnChange itself, so the form keeps no dependency on the watched columns. Only for a form that genuinely needs the declared binding, and say why in the plan.")] bool? AllowFormBoundOnChange = null);
