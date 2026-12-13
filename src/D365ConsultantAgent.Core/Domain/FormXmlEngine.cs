using System.Globalization;
using System.Xml.Linq;

namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Semantic FormXML patch engine (invariant I3, F-501): the agent never produces FormXML —
/// it calls named operations, and the server applies TARGETED edits to the existing document.
/// The rest of the XML is never rewritten, so unrelated customizations survive untouched.
/// Structure follows the official schema (Learn « Form XML schema », verified 18/07/2026):
/// form > tabs > tab > columns > column > sections > section > rows > row > cell > control,
/// plus form > formLibraries > Library and form > events > event > Handlers > Handler.
/// </summary>
public static class FormXmlEngine
{
    /// <summary>
    /// Standard field control class id — observed on real platform-generated forms
    /// (verified 18/07/2026 on a Dev environment; {270BD3DB-…} is the lookup/owner control).
    /// </summary>
    public const string StandardFieldClassId = "{4273EDBD-AC1D-40d3-9FB2-095C621B552D}";

    /// <summary>Client-side events a handler can be bound to (proposition #7).</summary>
    public static readonly IReadOnlyCollection<string> SupportedEvents = ["onload", "onsave", "onchange"];

    /// <summary>Ce qu'un refus de <c>onchange</c> enseigne : la raison, puis le motif à écrire (#127).</summary>
    public static string OnChangeGuidance(BindFormEventOperation operation)
    {
        var colonne = operation.Attribute ?? "the column";
        return $"an onchange handler declared IN THE FORM binds '{operation.FunctionName}' to the "
            + $"control of '{colonne}'. Three consequences, all bad: the form gains a dependency on "
            + "that column; removing the field from the tab drops the handler SILENTLY; and every "
            + "new column to watch needs another form patch, so another approval, for wiring.\n\n"
            + "Bind ONE handler on 'onload' instead, and let the script subscribe itself:\n\n"
            + $"    formContext.getAttribute(\"{colonne}\").addOnChange({operation.FunctionName});\n\n"
            + "The wiring then lives in versioned code rather than in form metadata, and watching "
            + "one more column costs an upsert_webresource — no form change at all.\n\n"
            + "If this form genuinely needs the declared binding, pass allowFormBoundOnChange=true "
            + "and say why in the plan.";
    }

    /// <summary>Applies one operation and returns the patched document.</summary>
    public static string Apply(string formXml, FormPatchOperation operation)
    {
        var document = Parse(formXml);
        var form = document.Root ?? throw new FormPatchException("The form XML has no root element.");

        switch (operation)
        {
            case AddFieldOperation add:
                ApplyAddField(form, add);
                break;
            case AddTabOperation addTab:
                ApplyAddTab(form, addTab);
                break;
            case MoveSectionOperation move:
                ApplyMoveSection(form, move);
                break;
            case SetVisibilityOperation visibility:
                ApplySetVisibility(form, visibility);
                break;
            case AddFormLibraryOperation library:
                ApplyAddLibrary(form, library);
                break;
            case BindFormEventOperation bind:
                ApplyBindEvent(form, bind);
                break;
            default:
                throw new FormPatchException($"Unsupported operation '{operation.GetType().Name}'.");
        }

        return document.ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>Logical names of every bound column already placed on the form.</summary>
    public static IReadOnlyCollection<string> BoundColumns(string formXml) =>
        Parse(formXml).Descendants("control")
            .Select(c => (string?)c.Attribute("datafieldname"))
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Select(name => name!.ToLowerInvariant())
            .Distinct()
            .ToList();

    private static XDocument Parse(string formXml)
    {
        if (string.IsNullOrWhiteSpace(formXml))
        {
            throw new FormPatchException("The form XML is empty.");
        }

        try
        {
            return XDocument.Parse(formXml, LoadOptions.PreserveWhitespace);
        }
        catch (System.Xml.XmlException ex)
        {
            throw new FormPatchException($"The form XML is not well formed: {ex.Message}");
        }
    }

    private static void ApplyAddField(XElement form, AddFieldOperation operation)
    {
        if (BoundColumnsOf(form).Contains(operation.Column.ToLowerInvariant()))
        {
            throw new FormPatchException($"Column '{operation.Column}' is already on the form.");
        }

        var section = FindSection(form, operation.Section)
            ?? throw new FormPatchException(
                $"Section '{operation.Section}' does not exist on the form. Available: {string.Join(", ", SectionNames(form))}.");

        var rows = section.Element("rows") ?? Added(section, new XElement("rows"));
        var cell = new XElement(
            "cell",
            new XAttribute("id", NewFormGuid()),
            new XAttribute("showlabel", "true"),
            new XElement("labels", new XElement("label",
                new XAttribute("description", operation.Label ?? operation.Column),
                new XAttribute("languagecode", operation.LanguageCode.ToString(CultureInfo.InvariantCulture)))),
            new XElement("control",
                new XAttribute("id", operation.Column),
                new XAttribute("classid", StandardFieldClassId),
                new XAttribute("datafieldname", operation.Column),
                new XAttribute("disabled", operation.Disabled ? "true" : "false")));

        rows.Add(new XElement("row", cell));
    }

    private static void ApplyAddTab(XElement form, AddTabOperation operation)
    {
        var tabs = form.Element("tabs") ?? Added(form, new XElement("tabs"));
        if (tabs.Elements("tab").Any(t => NameOf(t).Equals(operation.Name, StringComparison.OrdinalIgnoreCase)))
        {
            throw new FormPatchException($"Tab '{operation.Name}' already exists on the form.");
        }

        // A tab is only usable with at least one column and one section (schema: columns 1..1,
        // column 1..3, sections 1..1) — the engine creates the minimal valid skeleton.
        tabs.Add(new XElement(
            "tab",
            new XAttribute("name", operation.Name),
            new XAttribute("id", NewFormGuid()),
            new XAttribute("verticallayout", "true"),
            new XAttribute("visible", operation.Visible ? "true" : "false"),
            new XElement("labels", new XElement("label",
                new XAttribute("description", operation.Label ?? operation.Name),
                new XAttribute("languagecode", operation.LanguageCode.ToString(CultureInfo.InvariantCulture)))),
            new XElement("columns", new XElement(
                "column",
                new XAttribute("width", "100%"),
                new XElement("sections", new XElement(
                    "section",
                    new XAttribute("name", operation.SectionName),
                    new XAttribute("id", NewFormGuid()),
                    new XAttribute("showlabel", "true"),
                    new XAttribute("visible", "true"),
                    new XAttribute("columns", "1"),
                    new XElement("labels", new XElement("label",
                        new XAttribute("description", operation.SectionLabel ?? operation.SectionName),
                        new XAttribute("languagecode", operation.LanguageCode.ToString(CultureInfo.InvariantCulture)))),
                    new XElement("rows")))))));
    }

    private static void ApplyMoveSection(XElement form, MoveSectionOperation operation)
    {
        var section = FindSection(form, operation.Section)
            ?? throw new FormPatchException(
                $"Section '{operation.Section}' does not exist on the form. Available: {string.Join(", ", SectionNames(form))}.");

        var targetTab = FindTab(form, operation.TargetTab)
            ?? throw new FormPatchException(
                $"Tab '{operation.TargetTab}' does not exist on the form. Available: {string.Join(", ", TabNames(form))}.");

        var targetSections = targetTab.Descendants("sections").FirstOrDefault()
            ?? throw new FormPatchException($"Tab '{operation.TargetTab}' has no column/sections structure to receive a section.");

        if (targetSections.Elements("section").Any(s => s == section))
        {
            throw new FormPatchException($"Section '{operation.Section}' is already in tab '{operation.TargetTab}'.");
        }

        section.Remove();
        targetSections.Add(section);
    }

    private static void ApplySetVisibility(XElement form, SetVisibilityOperation operation)
    {
        var target = operation.TargetType.ToLowerInvariant() switch
        {
            "tab" => FindTab(form, operation.Target),
            "section" => FindSection(form, operation.Target),
            "field" => FindFieldCell(form, operation.Target),
            _ => throw new FormPatchException(
                $"Unsupported target type '{operation.TargetType}'. Supported: tab, section, field."),
        };

        if (target is null)
        {
            throw new FormPatchException(
                $"{operation.TargetType} '{operation.Target}' does not exist on the form.");
        }

        target.SetAttributeValue("visible", operation.Visible ? "true" : "false");
    }

    private static void ApplyAddLibrary(XElement form, AddFormLibraryOperation operation)
    {
        var libraries = form.Element("formLibraries") ?? Added(form, new XElement("formLibraries"));
        if (libraries.Elements("Library").Any(l =>
                ((string?)l.Attribute("name") ?? string.Empty).Equals(operation.WebResourceName, StringComparison.OrdinalIgnoreCase)))
        {
            return; // Idempotent: the library is already attached.
        }

        libraries.Add(new XElement(
            "Library",
            new XAttribute("name", operation.WebResourceName),
            new XAttribute("libraryUniqueId", NewFormGuid())));
    }

    private static void ApplyBindEvent(XElement form, BindFormEventOperation operation)
    {
        var eventName = operation.EventName.ToLowerInvariant();
        if (!SupportedEvents.Contains(eventName))
        {
            throw new FormPatchException(
                $"Unsupported event '{operation.EventName}'. Supported: {string.Join(", ", SupportedEvents)}.");
        }

        if (eventName == "onchange" && string.IsNullOrWhiteSpace(operation.Attribute))
        {
            throw new FormPatchException("An onchange handler must name the column it watches (attribute).");
        }

        // #127 — arbitrage du 21/08/2026. Un `onchange` déclaré dans le formulaire s'écrit
        // `<event name="onchange" attribute="...">` : le gestionnaire est attaché AU CONTRÔLE de la
        // colonne. Le formulaire gagne donc une dépendance sur elle, retirer le champ de l'onglet
        // emporte le gestionnaire SANS UN MOT, et chaque nouveau champ à écouter impose un nouveau
        // patch de formulaire — donc une nouvelle approbation, pour du câblage.
        //
        // Le motif correct met TOUT dans le `onload` : un seul gestionnaire déclaré, et le script
        // s'abonne lui-même aux colonnes qu'il surveille. Le câblage vit alors dans du code
        // versionné plutôt que dans des métadonnées de formulaire.
        if (eventName == "onchange" && !operation.AllowFormBoundOnChange)
        {
            throw new FormPatchException(OnChangeGuidance(operation));
        }

        // The library must be attached first: a handler pointing at an unknown library breaks
        // the form at runtime (the platform cannot resolve the script).
        var libraries = form.Element("formLibraries");
        var libraryAttached = libraries?.Elements("Library").Any(l =>
            ((string?)l.Attribute("name") ?? string.Empty).Equals(operation.LibraryName, StringComparison.OrdinalIgnoreCase)) ?? false;
        if (!libraryAttached)
        {
            throw new FormPatchException(
                $"Library '{operation.LibraryName}' is not attached to the form: add it first (add_form_library).");
        }

        var events = form.Element("events") ?? Added(form, new XElement("events"));
        var target = events.Elements("event").FirstOrDefault(e =>
            ((string?)e.Attribute("name") ?? string.Empty).Equals(eventName, StringComparison.OrdinalIgnoreCase)
            && (eventName != "onchange"
                || ((string?)e.Attribute("attribute") ?? string.Empty).Equals(operation.Attribute, StringComparison.OrdinalIgnoreCase)));

        if (target is null)
        {
            target = new XElement(
                "event",
                new XAttribute("name", eventName),
                new XAttribute("application", "false"),
                new XAttribute("active", "false"));
            if (eventName == "onchange")
            {
                target.SetAttributeValue("attribute", operation.Attribute);
                target.SetAttributeValue("eventType", "DataEvent");
            }

            events.Add(target);
        }

        var handlers = target.Element("Handlers") ?? Added(target, new XElement("Handlers"));
        if (handlers.Elements("Handler").Any(h =>
                ((string?)h.Attribute("functionName") ?? string.Empty).Equals(operation.FunctionName, StringComparison.Ordinal)
                && ((string?)h.Attribute("libraryName") ?? string.Empty).Equals(operation.LibraryName, StringComparison.OrdinalIgnoreCase)))
        {
            return; // Idempotent: this handler is already bound to this event.
        }

        handlers.Add(new XElement(
            "Handler",
            new XAttribute("functionName", operation.FunctionName),
            new XAttribute("libraryName", operation.LibraryName),
            new XAttribute("handlerUniqueId", NewFormGuid()),
            new XAttribute("enabled", "true"),
            new XAttribute("parameters", operation.Parameters ?? string.Empty),
            new XAttribute("passExecutionContext", operation.PassExecutionContext ? "true" : "false")));
    }

    private static XElement Added(XElement parent, XElement child)
    {
        parent.Add(child);
        return child;
    }

    private static string NewFormGuid() => $"{{{Guid.NewGuid().ToString().ToUpperInvariant()}}}";

    /// <summary>
    /// Addressable key of a tab/section: its name when it has one, otherwise its id.
    /// Platform-generated forms name neither (verified on a real environment), so operations
    /// must accept both — this is what get_form_xml surfaces to the agent.
    /// </summary>
    public static string Identify(XElement element)
    {
        var name = (string?)element.Attribute("name");
        return string.IsNullOrWhiteSpace(name) ? (string?)element.Attribute("id") ?? string.Empty : name;
    }

    private static bool Matches(XElement element, string target) =>
        Identify(element).Equals(target, StringComparison.OrdinalIgnoreCase)
        || (((string?)element.Attribute("id")) ?? string.Empty).Trim('{', '}')
            .Equals(target.Trim('{', '}'), StringComparison.OrdinalIgnoreCase);

    private static string NameOf(XElement element) => (string?)element.Attribute("name") ?? string.Empty;

    private static IReadOnlyCollection<string> BoundColumnsOf(XElement form) =>
        form.Descendants("control")
            .Select(c => ((string?)c.Attribute("datafieldname"))?.ToLowerInvariant())
            .Where(name => name is not null)
            .Select(name => name!)
            .ToList();

    private static XElement? FindTab(XElement form, string target) =>
        form.Descendants("tab").FirstOrDefault(t => Matches(t, target));

    private static XElement? FindSection(XElement form, string target) =>
        form.Descendants("section").FirstOrDefault(s => Matches(s, target));

    private static XElement? FindFieldCell(XElement form, string column) =>
        form.Descendants("control")
            .FirstOrDefault(c => ((string?)c.Attribute("datafieldname") ?? string.Empty)
                .Equals(column, StringComparison.OrdinalIgnoreCase))
            ?.Parent;

    private static IEnumerable<string> TabNames(XElement form) =>
        form.Descendants("tab").Select(Identify).Where(n => n.Length > 0);

    private static IEnumerable<string> SectionNames(XElement form) =>
        form.Descendants("section").Select(Identify).Where(n => n.Length > 0);
}

/// <summary>Base of the semantic form operations (I3: named operations, never raw XML).</summary>
public abstract record FormPatchOperation;

/// <summary>Places an existing column in a section of the form.</summary>
public sealed record AddFieldOperation(
    string Column,
    string Section,
    string? Label = null,
    bool Disabled = false,
    int LanguageCode = 1033) : FormPatchOperation;

/// <summary>Adds a tab with its first section (minimal valid skeleton).</summary>
public sealed record AddTabOperation(
    string Name,
    string? Label = null,
    string SectionName = "section_1",
    string? SectionLabel = null,
    bool Visible = true,
    int LanguageCode = 1033) : FormPatchOperation;

/// <summary>Moves an existing section into another tab.</summary>
public sealed record MoveSectionOperation(string Section, string TargetTab) : FormPatchOperation;

/// <summary>Shows or hides a tab, a section or a field cell.</summary>
public sealed record SetVisibilityOperation(string TargetType, string Target, bool Visible) : FormPatchOperation;

/// <summary>Attaches a JavaScript web resource library to the form (proposition #7).</summary>
public sealed record AddFormLibraryOperation(string WebResourceName) : FormPatchOperation;

/// <summary>Binds a function of an attached library to a form event (proposition #7).</summary>
/// <param name="AllowFormBoundOnChange">
/// Échappatoire pour un <c>onchange</c> déclaré <b>dans le formulaire</b>, refusé par défaut (#127).
/// Voir <see cref="FormXmlEngine.OnChangeGuidance"/> pour la raison et le motif à suivre.
/// </param>
public sealed record BindFormEventOperation(
    string EventName,
    string LibraryName,
    string FunctionName,
    string? Attribute = null,
    string? Parameters = null,
    bool PassExecutionContext = true,
    bool AllowFormBoundOnChange = false) : FormPatchOperation;

/// <summary>Raised when an operation cannot apply to the form (coded validation, nothing written).</summary>
public sealed class FormPatchException : InvalidOperationException
{
    public FormPatchException(string message) : base($"Form patch refused: {message}")
    {
    }
}
