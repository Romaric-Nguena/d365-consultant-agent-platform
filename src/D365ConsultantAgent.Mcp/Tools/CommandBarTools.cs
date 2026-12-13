using System.ComponentModel;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

/// <summary>
/// Command bar tools (F-503) on modern commanding. A button carries JavaScript when code is
/// needed, or nothing but configuration otherwise. Reading is open; the three write tools sit
/// behind the central I2 gate. Classic commands not yet migrated by the platform are refused
/// explicitly (Microsoft limitation), never silently.
///
/// <para><b>Où ces boutons se voient, et où ils ne se voient pas (#158).</b> Constaté le 25/08/2026
/// sur le bouton <i>Submit</i> du ticket 205, qui fonctionnait dans l'application et restait
/// introuvable partout ailleurs. Un enregistrement <c>appaction</c> est du <b>modern commanding</b> :
/// <list type="bullet">
/// <item>Ribbon Workbench ne le montrera <b>jamais</b> — il lit le <c>RibbonDiffXml</c>, donc le
/// classic commanding. C'est pourtant le premier outil vers lequel un consultant se tourne.</item>
/// <item>La liste « Objects » d'une solution <b>n'affiche pas</b> les App Actions. Une solution qui
/// annonce deux objets peut en contenir trois.</item>
/// <item>Il s'édite par le <b>concepteur de commandes</b>, atteint depuis l'application et non
/// depuis la solution.</item>
/// </list>
/// Le composant est bien dans la solution et s'exporte : vérifié par l'export dépaqueté
/// (<c>appactions/&lt;uniquename&gt;/appaction.xml</c>) et par la boîte de dépendances du portail,
/// qui le donne « App Action, Published ». <b>Le manque était de ne le dire nulle part</b> : le
/// livrable existe, il est simplement invisible aux deux endroits où on le cherche.</para>
/// </summary>
[McpServerToolType]
public sealed class CommandBarTools
{
    private readonly ICommandBarService _commands;

    public CommandBarTools(ICommandBarService commands)
    {
        _commands = commands;
    }

    [McpServerTool(Name = "list_command_buttons")]
    [Description("Lists the MODERN commands of a table with their configured action: unique name, label, location, hidden and managed state, its icon, AND the JavaScript web resource, function and parameters each one runs. Read this first when a button does nothing: an empty javaScriptParameters means the function is called with no argument at all. A null fontIcon means no icon was ever set, so the platform draws its generic puzzle-piece glyph — that is what an 'unfinished-looking' button is, and update_command_button fixes it. Classic commands not yet migrated by the platform do not appear.")]
    public async Task<IReadOnlyList<CommandButtonInfo>> ListAsync(
        [Description("Table logical name.")] string table,
        [Description("Optional filter: Form, MainGrid, SubGrid, AssociatedGrid, QuickForm.")] string? location = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await _commands.ListButtonsAsync(table, location, cancellationToken);
        }
        catch (Exception ex) when (ex is CommandBarException or DataverseGatewayException or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "add_command_button")]
    [Description("Adds a button to a command bar. Give javaScriptWebResource AND javaScriptFunction for a scripted button; omit both for a configuration-only button. ALWAYS SET fontIcon: leaving it empty ships the platform's generic puzzle-piece glyph, which users read as an unfinished button sitting next to Save and Delete — the icon is part of delivering the feature, not decoration. The button joins the run's FIX. SAY THIS IN THE DELIVERY REPORT: the button is a MODERN command, so it will NOT appear in Ribbon Workbench (which reads RibbonDiffXml, i.e. classic commanding) and NOT in the solution's Objects list (which does not render App Actions); it is edited by hand through the app's command bar designer, not from the solution. It IS in the solution and exports normally. Whoever inherits this ticket will look in the two places that show nothing. Requires an approved plan (runId + planHash).")]
    public Task<CommandButtonResult> AddAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Table logical name.")] string table,
        [Description("Button label shown to users.")] string label,
        [Description("Location: Form (default), MainGrid, SubGrid, AssociatedGrid, QuickForm.")] string location = "Form",
        [Description("JS web resource holding the function (e.g. cts_/js/invoice_form.js).")] string? javaScriptWebResource = null,
        [Description("JS function called on click (e.g. Invoice.onValidate).")] string? javaScriptFunction = null,
        [Description("JSON array of parameter objects — NOT a comma-separated list. Use [{\"type\":5}] to pass the form context (PrimaryControl). Omitting it means the function is called with NO argument, which makes the button look inert.")] string? javaScriptParameters = null,
        [Description("Tooltip description.")] string? tooltip = null,
        [Description("Fluent UI icon name, exactly as the command designer's icon picker lists it (e.g. Send, Save, Delete, CheckMark, Mail). Do NOT leave it empty: the platform then falls back to a generic puzzle-piece glyph. Propose one at G1 with the label, so the human approves what users will actually see — an icon is a client-visible choice, not a detail. If you are unsure a name exists, say so and let the human pick rather than guessing: the value is written as given and only the published app shows the result.")] string? fontIcon = null,
        [Description("Display order in the bar.")] decimal? sequence = null,
        [Description("Unique name. Generated from the label when omitted — LEAVE IT EMPTY unless you are reproducing an existing name, because the generated form is what makes the button editable in the command designer.")] string? uniqueName = null,
        [Description("Unique name of the app whose command bar receives the button (see list_apps). Omit it when a single unmanaged app exposes the table and the server will resolve it; with several, the call is REFUSED and names them — the button belongs to one app's bar and its name cannot be changed afterwards, so that choice belongs in the approved plan.")] string? appUniqueName = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _commands.AddButtonAsync(id, new AddCommandButtonInput(
            table, label, location, uniqueName, javaScriptWebResource, javaScriptFunction,
            javaScriptParameters, tooltip, fontIcon, sequence, appUniqueName), cancellationToken));
    }

    [McpServerTool(Name = "update_command_button")]
    [Description("Changes an existing modern command: label, tooltip, icon, order, or its JavaScript action (web resource, function, AND parameters). Null fields are left untouched. If a button does nothing when clicked, check javaScriptParameters first: without PrimaryControl the function is called with no arguments at all. Requires an approved plan (runId + planHash).")]
    public Task<CommandButtonResult> UpdateAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Unique name of the command (see list_command_buttons).")] string uniqueName,
        [Description("New label.")] string? label = null,
        [Description("New tooltip.")] string? tooltip = null,
        [Description("New Fluent UI icon name, as the command designer's picker lists it (e.g. Send, Save, CheckMark). This is also the fix when an existing button shows the generic puzzle-piece glyph: it means no icon was ever set on it.")] string? fontIcon = null,
        [Description("New display order.")] decimal? sequence = null,
        [Description("New JS web resource (with javaScriptFunction).")] string? javaScriptWebResource = null,
        [Description("New JS function (with javaScriptWebResource).")] string? javaScriptFunction = null,
        [Description("JSON array of parameter objects — NOT a comma-separated list. Use [{\"type\":5}] to pass the form context (PrimaryControl); measured on a real environment, Microsoft does not document this schema. Without it a modern command calls the function with NO argument at all and the button appears to do nothing.")] string? javaScriptParameters = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _commands.UpdateButtonAsync(id, new UpdateCommandButtonInput(
            uniqueName, label, tooltip, fontIcon, sequence, javaScriptWebResource, javaScriptFunction,
            javaScriptParameters), cancellationToken));
    }

    [McpServerTool(Name = "hide_command_button")]
    [Description("Hides (or shows again) an existing modern command — pure configuration, no JavaScript. ALSO THE FIRST STEP OF A MIGRATION: a command written before 26/08/2026 carries a short name the command designer cannot list, and a unique name is immutable. Hide it here, then call add_command_button with the same label — a hidden short-name command no longer blocks its replacement, and the new one carries the app segment that makes it editable by hand. The hidden one is never deleted (no tool removes a command from the environment) and stays a component of its FIX solution, so say so in the delivery report. Requires an approved plan (runId + planHash).")]
    public Task<CommandButtonResult> HideAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Unique name of the command (see list_command_buttons).")] string uniqueName,
        [Description("true hides the button (default), false shows it again.")] bool hidden = true,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _commands.HideButtonAsync(id, uniqueName, hidden, cancellationToken));
    }

    private static async Task<T> ExecuteAsync<T>(string runId, Func<Guid, Task<T>> operation)
    {
        if (!Guid.TryParse(runId, out var id))
        {
            throw new McpException($"'{runId}' is not a valid run id (GUID expected).");
        }

        try
        {
            return await operation(id);
        }
        catch (Exception ex) when (ex is RunNotFoundException
            or CommandBarException
            or DataverseGatewayException
            or InvalidOperationException
            or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }
}
