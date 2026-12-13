using System.Text.RegularExpressions;

namespace D365ConsultantAgent.Knowledge;

/// <summary>One parsed C# class with plugin-oriented heuristics.</summary>
public sealed record ParsedCSharpClass(
    string ClassName,
    string? Namespace,
    IReadOnlyList<string> BaseTypes,
    IReadOnlyList<string> Methods,
    IReadOnlyList<string> Entities,
    IReadOnlyList<string> Messages,
    bool IsPlugin,
    string Excerpt);

/// <summary>
/// Lightweight C# parser (regex-based — enough for indexing, no Roslyn dependency): classes,
/// methods, and plugin heuristics — Dataverse entity names from SDK call sites, messages from
/// context checks and class name patterns.
/// </summary>
public static partial class CSharpCodeParser
{
    private const int ExcerptLines = 30;

    [GeneratedRegex(@"namespace\s+([\w.]+)")]
    private static partial Regex NamespaceRegex();

    [GeneratedRegex(@"(?:public|internal|protected|private)?\s*(?:sealed\s+|abstract\s+|static\s+|partial\s+)*class\s+(\w+)(?:\s*:\s*([^\r\n{]+))?")]
    private static partial Regex ClassRegex();

    [GeneratedRegex(@"(?:public|private|protected|internal)\s+(?:static\s+|async\s+|virtual\s+|override\s+|sealed\s+)*[\w<>\[\],\s\.\?]+?\s+(\w+)\s*\(")]
    private static partial Regex MethodRegex();

    [GeneratedRegex(@"(?:PrimaryEntityName\s*[=!]=\s*|new\s+Entity\(\s*|new\s+QueryExpression\(\s*|\.Delete\(\s*|\.Retrieve\(\s*|EntityLogicalName\s*[=!]=\s*|\.LogicalName\s*[=!]=\s*)""([a-z][a-z0-9_]*)""")]
    private static partial Regex EntityRegexRaw();

    [GeneratedRegex(@"MessageName\s*[=!]=\s*""(\w+)""")]
    private static partial Regex MessageRegexRaw();

    private static readonly string[] KnownMessages =
        ["Create", "Update", "Delete", "Retrieve", "RetrieveMultiple", "Associate", "Disassociate", "SetState", "Assign"];

    public static IReadOnlyList<ParsedCSharpClass> Parse(string fileContent)
    {
        var lines = fileContent.Split('\n');
        var namespaceName = NamespaceRegex().Match(fileContent) is { Success: true } ns ? ns.Groups[1].Value : null;

        var entities = ExtractEntities(fileContent);
        var messages = ExtractMessages(fileContent);
        var methods = MethodRegex().Matches(fileContent)
            .Select(m => m.Groups[1].Value)
            .Where(name => !KnownMessages.Contains(name) || fileContent.Contains($"{name}("))
            .Distinct()
            .ToList();

        var classes = new List<ParsedCSharpClass>();
        foreach (Match match in ClassRegex().Matches(fileContent))
        {
            var className = match.Groups[1].Value;
            var baseTypes = match.Groups[2].Success
                ? match.Groups[2].Value.Split(',').Select(t => t.Trim()).Where(t => t.Length > 0).ToList()
                : [];
            var isPlugin = baseTypes.Any(t => t is "IPlugin" || t.Contains("PluginBase"));

            // Message heuristic from the class name (PostCreate, PreUpdatePlugin, Delete...).
            var nameMessages = KnownMessages
                .Where(m => className.Contains(m, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var classLine = FindLine(lines, match.Value.Split('\n')[0].Trim());
            var excerpt = string.Join('\n', lines.Skip(classLine).Take(ExcerptLines)).TrimEnd();

            classes.Add(new ParsedCSharpClass(
                className,
                namespaceName,
                baseTypes,
                methods,
                entities,
                messages.Union(nameMessages).Distinct().ToList(),
                isPlugin,
                excerpt));
        }

        return classes;
    }

    private static List<string> ExtractEntities(string content)
    {
        var entities = new List<string>();
        foreach (Match m in EntityRegexRaw().Matches(content))
        {
            for (var g = 1; g < m.Groups.Count; g++)
            {
                if (m.Groups[g].Success)
                {
                    entities.Add(m.Groups[g].Value);
                }
            }
        }

        return entities.Distinct().OrderBy(e => e, StringComparer.Ordinal).ToList();
    }

    private static List<string> ExtractMessages(string content) =>
        MessageRegexRaw().Matches(content)
            .Select(m => m.Groups[1].Value)
            .Distinct()
            .ToList();

    private static int FindLine(string[] lines, string needle)
    {
        for (var i = 0; i < lines.Length; i++)
        {
            if (lines[i].Contains(needle, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return 0;
    }
}
