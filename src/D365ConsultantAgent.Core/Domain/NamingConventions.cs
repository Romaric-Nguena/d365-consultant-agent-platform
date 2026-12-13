using System.Text.Json;
using System.Text.RegularExpressions;

namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Naming conventions by component/column type — coded rule; reference data in
/// docs/ARCHITECTURE.md (ESN Build conventions confirmed by the product
/// owner). Patterns apply to the STEM of a schema name (the part after the publisher
/// prefix and its underscore), case-sensitively: logical names are lowercase English.
/// ClientProfile.NamingConventionsJson may override any pattern per type key through its
/// "columnPatterns" object (the ESN-level defaults entity arrives with F-401).
/// Type keys without a documented convention (e.g. global option sets beyond the general
/// lowercase rule) and component families without write tools yet (workflows, roles,
/// plugins, environment variables) plug into this same table when their tools land.
/// </summary>
public sealed class NamingConventions
{
    private const string ReservedSuffixes = "id|date|currency|code|int|dec|file|img";

    private static readonly IReadOnlyDictionary<string, NamingRule> DefaultRules =
        new Dictionary<string, NamingRule>(StringComparer.OrdinalIgnoreCase)
        {
            ["table"] = new("^[a-z][a-z0-9]*$", "<prefix>_<name> (lowercase letters/digits)"),
            ["optionset"] = new("^[a-z][a-z0-9]*$", "<prefix>_<name> (lowercase letters/digits)"),
            ["text"] = new($"^(?![a-z0-9]*(?:{ReservedSuffixes})$)[a-z][a-z0-9]*$",
                "<prefix>_<name> without a reserved type suffix (id, date, currency, code, int, dec, file, img)"),
            ["multiline"] = new($"^(?![a-z0-9]*(?:{ReservedSuffixes})$)[a-z][a-z0-9]*$",
                "<prefix>_<name> without a reserved type suffix (id, date, currency, code, int, dec, file, img)"),
            ["integer"] = new("^[a-z][a-z0-9]*int$", "<prefix>_<name>int"),
            ["decimal"] = new("^[a-z][a-z0-9]*dec$", "<prefix>_<name>dec"),
            ["datetime"] = new("^[a-z][a-z0-9]*date$", "<prefix>_<name>date"),
            ["date"] = new("^[a-z][a-z0-9]*date$", "<prefix>_<name>date"),
            ["boolean"] = new("^is[a-z][a-z0-9]*$", "<prefix>_is<name>"),
            ["choice"] = new("^[a-z][a-z0-9]*code$", "<prefix>_<name>code"),
            ["lookup"] = new("^[a-z][a-z0-9]*id$", "<prefix>_<name>id"),
            ["currency"] = new("^[a-z][a-z0-9]*currency$", "<prefix>_<name>currency"),
            ["file"] = new("^[a-z][a-z0-9]*file$", "<prefix>_<name>file"),
            ["image"] = new("^[a-z][a-z0-9]*img$", "<prefix>_<name>img"),
        };

    private readonly IReadOnlyDictionary<string, NamingRule> _rules;

    private NamingConventions(IReadOnlyDictionary<string, NamingRule> rules)
    {
        _rules = rules;
    }

    /// <summary>The product defaults (ESN seed from the reference spec).</summary>
    public static NamingConventions ProductDefault { get; } = new(DefaultRules);

    /// <summary>
    /// Resolves the conventions for a tenant: the "columnPatterns" object of the profile's
    /// naming conventions JSON overrides the product default per type key.
    /// </summary>
    public static NamingConventions FromProfileJson(string? namingConventionsJson) =>
        FromLayers(namingConventionsJson);

    /// <summary>
    /// Layered resolution (3-level model, #12): product defaults ← each JSON layer in order
    /// (ESN defaults first, then the client profile) — later layers win per type key.
    /// </summary>
    public static NamingConventions FromLayers(params string?[] layers)
    {
        var rules = new Dictionary<string, NamingRule>(DefaultRules, StringComparer.OrdinalIgnoreCase);
        var overridden = false;

        foreach (var layer in layers)
        {
            if (string.IsNullOrWhiteSpace(layer))
            {
                continue;
            }

            try
            {
                using var document = JsonDocument.Parse(layer);
                if (!document.RootElement.TryGetProperty("columnPatterns", out var overrides)
                    || overrides.ValueKind != JsonValueKind.Object)
                {
                    continue;
                }

                foreach (var property in overrides.EnumerateObject())
                {
                    if (property.Value.ValueKind == JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(property.Value.GetString()))
                    {
                        var pattern = property.Value.GetString()!;
                        rules[property.Name] = new NamingRule(pattern, $"a name matching the configured pattern '{pattern}'");
                        overridden = true;
                    }
                }
            }
            catch (JsonException)
            {
                throw new ArgumentException("The naming conventions JSON of a profile layer is not valid JSON.");
            }
        }

        return overridden ? new NamingConventions(rules) : ProductDefault;
    }

    /// <summary>
    /// Validates the stem of a prefixed schema name against the convention of the given type
    /// key. Unknown type keys carry no convention. Throws <see cref="NamingViolationException"/>.
    /// </summary>
    public void Validate(string typeKey, string schemaName, string prefix)
    {
        if (!_rules.TryGetValue(typeKey, out var rule))
        {
            return;
        }

        var stem = schemaName.Length > prefix.Length + 1 ? schemaName[(prefix.Length + 1)..] : string.Empty;
        if (!Regex.IsMatch(stem, rule.Pattern, RegexOptions.None, TimeSpan.FromSeconds(1)))
        {
            throw new NamingViolationException(schemaName, typeKey, rule.Expected.Replace("<prefix>", prefix));
        }
    }

    /// <summary>
    /// The conventions actually in force, per type key, as the human-readable expectation the
    /// validator would print on refusal.
    /// </summary>
    /// <remarks>
    /// Exists so an agent can read the rules <b>before</b> planning rather than discover them by
    /// breaking one. Constaté le 29/07/2026 en jouant le ticket T2 : le refus de `demo_vatrate`
    /// (décimal → <c>&lt;name&gt;dec</c>) est arrivé après approbation du plan, ce qui a invalidé
    /// ce plan et dérangé l'humain une seconde fois — pour une règle que le produit connaissait
    /// depuis le début.
    ///
    /// C'est délibérément la <b>même</b> table de règles que <see cref="Validate"/> consulte, et le
    /// même texte : deux sources se seraient désynchronisées, et une documentation qui ment sur la
    /// règle appliquée est pire que pas de documentation.
    /// </remarks>
    /// <param name="prefix">Publisher prefix, substituted into the expectations so they read as concrete names.</param>
    public IReadOnlyDictionary<string, string> Describe(string prefix) =>
        _rules.ToDictionary(
            rule => rule.Key,
            rule => rule.Value.Expected.Replace("<prefix>", prefix),
            StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The conforming 1:N relationship schema name for the documented motif
    /// [prefix]_[parent]_1toN_[child]_[key] — publisher prefix kept (platform requirement +
    /// invariant I8; divergence from the source doc recorded in the reference spec).
    /// </summary>
    public static string BuildRelationshipName(string prefix, string referencedTable, string referencingTable, string lookupSchemaName)
    {
        return $"{prefix}_{Stem(referencedTable)}_1toN_{Stem(referencingTable)}_{Stem(lookupSchemaName)}";

        static string Stem(string logicalName)
        {
            var separator = logicalName.IndexOf('_');
            return separator > 0 && separator < logicalName.Length - 1
                ? logicalName[(separator + 1)..]
                : logicalName;
        }
    }

    private sealed record NamingRule(string Pattern, string Expected);
}

/// <summary>Raised when a schema name violates the naming convention of its type (coded rule).</summary>
public sealed class NamingViolationException : InvalidOperationException
{
    public NamingViolationException(string schemaName, string typeKey, string expected)
        : base($"Schema name '{schemaName}' refused: it does not follow the '{typeKey}' naming convention — " +
               $"expected {expected} (reference: docs/ARCHITECTURE.md).")
    {
        SchemaName = schemaName;
        TypeKey = typeKey;
    }

    public string SchemaName { get; }

    public string TypeKey { get; }
}
