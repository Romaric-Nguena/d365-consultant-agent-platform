using System.Xml;
using System.Xml.Linq;
using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.Dataverse;

/// <summary>
/// Server-side FetchXML validation and LayoutXML construction (invariant I3): the LLM never
/// writes a full component XML — the fetch query is checked in code against the table metadata
/// and the grid layout is always generated here.
/// </summary>
public static class ViewXmlEngine
{
    /// <summary>Builds a simple fetch query over the given columns (used when no FetchXML is provided).</summary>
    public static string BuildFetchXml(string tableLogicalName, IReadOnlyList<string> columns)
    {
        var entity = new XElement("entity", new XAttribute("name", tableLogicalName));
        foreach (var column in columns)
        {
            entity.Add(new XElement("attribute", new XAttribute("name", column)));
        }

        return new XElement("fetch", entity).ToString(SaveOptions.DisableFormatting);
    }

    /// <summary>
    /// Validates a fetch query against the target table: well-formed XML (no DTD), a single
    /// entity matching the table, only existing columns in attributes/conditions/orders,
    /// explicit attributes only. Returns the top-level attribute names, in document order.
    /// </summary>
    public static IReadOnlyList<string> ValidateFetchXml(string fetchXml, DataverseTableInfo table)
    {
        if (string.IsNullOrWhiteSpace(fetchXml))
        {
            throw new FetchXmlValidationException("the fetchXml is empty.");
        }

        XDocument document;
        try
        {
            using var reader = XmlReader.Create(
                new StringReader(fetchXml),
                new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            document = XDocument.Load(reader);
        }
        catch (XmlException ex)
        {
            throw new FetchXmlValidationException($"the XML is malformed at line {ex.LineNumber}: {ex.Message}");
        }

        var fetch = document.Root;
        if (fetch is null || fetch.Name.LocalName != "fetch")
        {
            throw new FetchXmlValidationException($"the root element must be <fetch> (found <{fetch?.Name.LocalName}>).");
        }

        var entities = fetch.Elements("entity").ToList();
        if (entities.Count != 1)
        {
            throw new FetchXmlValidationException($"exactly one <entity> is expected under <fetch> (found {entities.Count}).");
        }

        var entity = entities[0];
        var entityName = entity.Attribute("name")?.Value;
        if (!string.Equals(entityName, table.LogicalName, StringComparison.OrdinalIgnoreCase))
        {
            throw new FetchXmlValidationException(
                $"the <entity> targets '{entityName}' but the view belongs to '{table.LogicalName}'.");
        }

        if (entity.Elements("all-attributes").Any())
        {
            throw new FetchXmlValidationException("<all-attributes> is not allowed in views: list the columns explicitly.");
        }

        var known = new HashSet<string>(table.AttributeNames, StringComparer.OrdinalIgnoreCase);

        var attributes = entity.Elements("attribute")
            .Select(a => a.Attribute("name")?.Value ?? string.Empty)
            .ToList();
        if (attributes.Count == 0)
        {
            throw new FetchXmlValidationException("the view selects no column: add at least one <attribute>.");
        }

        foreach (var name in attributes.Where(n => !known.Contains(n)))
        {
            throw new FetchXmlValidationException(
                $"the column '{name}' does not exist on table '{table.LogicalName}'.");
        }

        // Conditions and orders of the top-level entity must also reference existing columns.
        var referenced = entity.Descendants("condition")
            .Where(c => c.Ancestors("link-entity").Any() == false)
            .Select(c => c.Attribute("attribute")?.Value)
            .Concat(entity.Elements("order").Select(o => o.Attribute("attribute")?.Value))
            .Where(n => !string.IsNullOrEmpty(n));
        foreach (var name in referenced.Where(n => !known.Contains(n!)))
        {
            throw new FetchXmlValidationException(
                $"the filter/sort column '{name}' does not exist on table '{table.LogicalName}'.");
        }

        return attributes;
    }

    /// <summary>Validates layout columns against the table, then builds the grid LayoutXML.</summary>
    public static string BuildLayoutXml(DataverseTableInfo table, IReadOnlyList<string> columns)
    {
        if (columns.Count == 0)
        {
            throw new FetchXmlValidationException("the view layout needs at least one column.");
        }

        var known = new HashSet<string>(table.AttributeNames, StringComparer.OrdinalIgnoreCase);
        foreach (var column in columns.Where(c => !known.Contains(c)))
        {
            throw new FetchXmlValidationException(
                $"the layout column '{column}' does not exist on table '{table.LogicalName}'.");
        }

        var row = new XElement("row",
            new XAttribute("name", "result"),
            new XAttribute("id", table.PrimaryIdAttribute));
        foreach (var column in columns)
        {
            row.Add(new XElement("cell",
                new XAttribute("name", column),
                new XAttribute("width", 150)));
        }

        var grid = new XElement("grid",
            new XAttribute("name", "resultset"),
            new XAttribute("object", table.ObjectTypeCode),
            new XAttribute("jump", columns[0]),
            new XAttribute("select", 1),
            new XAttribute("icon", 1),
            new XAttribute("preview", 1),
            row);

        return grid.ToString(SaveOptions.DisableFormatting);
    }
}
