using System.Text.Json;
using System.Text.Json.Nodes;

namespace D365ConsultantAgent.Core.Domain;

/// <summary>Une étape d'un flux : son nom, ce qu'elle fait, et par quel connecteur.</summary>
/// <param name="Connector">
/// Tiré de <c>inputs.host.apiId</c> — « /providers/Microsoft.PowerApps/apis/shared_office365 » donne
/// « shared_office365 ». C'est ce qui répond à « ce flux touche-t-il SharePoint ? ».
/// </param>
/// <param name="Parameters">
/// Les paramètres <b>scalaires</b> de l'étape, seuls patchables. Une valeur structurée n'est pas
/// rendue ici : la remplacer ne serait pas un patch ciblé mais de l'authoring.
/// </param>
public sealed record FlowStep(
    string Name,
    string Type,
    string? Kind,
    string? Connector,
    string? OperationId,
    IReadOnlyDictionary<string, string> Parameters,
    IReadOnlyList<string> RunAfter);

/// <summary>Un flux lu depuis son <c>clientdata</c>.</summary>
public sealed record FlowDefinition(
    IReadOnlyList<FlowStep> Triggers,
    IReadOnlyList<FlowStep> Actions,
    IReadOnlyList<string> ConnectionReferences);

/// <summary>Ce que le <c>clientdata</c> ne permet pas de faire, dit plutôt que subi.</summary>
public sealed class FlowDefinitionException(string message) : Exception(message);

/// <summary>
/// Lecture et <b>patch ciblé</b> du <c>clientdata</c> d'un flux (ADR-020, étape (a)).
///
/// <para><b>Où passe l'invariant I1.</b> Un flux est un programme : déclencheur, actions,
/// conditions, boucles. Laisser le modèle écrire ce JSON, c'est exactement ce que I1 interdit — un
/// JSON plausible mais faux s'écrit sans erreur, se publie, et ne se découvre qu'à l'exécution, chez
/// l'utilisateur. Ici le modèle n'écrit <b>rien</b> : il <b>désigne</b> une étape et un paramètre par
/// leur nom, et fournit une <b>valeur scalaire</b>. Le serveur localise le nœud et le remplace. La
/// structure du flux est donc hors d'atteinte du modèle, par construction et non par consigne.</para>
///
/// <para><b>Pourquoi le refus sur une valeur structurée.</b> Remplacer un objet ou un tableau par un
/// autre, ce n'est plus changer une valeur : c'est réécrire une partie du programme. La frontière est
/// posée là, et elle est vérifiable — le type du nœud existant la tranche, pas une appréciation.</para>
/// </summary>
public static class FlowClientData
{
    private const string Proprietes = "properties";
    private const string Definition = "definition";

    public static FlowDefinition Read(string? clientData)
    {
        var racine = Analyser(clientData);
        var definition = racine[Proprietes]?[Definition]
            ?? throw new FlowDefinitionException(
                "This clientdata holds no properties.definition: it is not the definition of a "
                + "modern cloud flow. Check that this really is a flow (category 5) and not a classic "
                + "workflow or a business process flow.");

        return new FlowDefinition(
            LireEtapes(definition["triggers"]),
            LireEtapes(definition["actions"]),
            [.. (racine[Proprietes]?["connectionReferences"] as JsonObject ?? [])
                .Select(c => c.Value?["api"]?["name"]?.GetValue<string>() ?? c.Key)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)]);
    }

    /// <summary>
    /// Remplace la valeur <b>scalaire</b> d'un paramètre d'une étape, et rend le nouveau clientdata
    /// avec l'ancienne valeur — celle-ci est journalisée : un patch ciblé doit pouvoir se défaire.
    /// </summary>
    public static (string ClientData, string? PreviousValue) PatchParameter(
        string? clientData, string stepName, string parameterName, string value)
    {
        var racine = Analyser(clientData);
        var definition = racine[Proprietes]?[Definition]
            ?? throw new FlowDefinitionException("This clientdata holds no properties.definition.");

        var etape = Trouver(definition, stepName)
            ?? throw new FlowDefinitionException(
                $"No step named '{stepName}' in this flow. Available steps: "
                + $"{Enumerer(definition)}. The names are the flow's own, with spaces replaced by "
                + "underscores — read them with read_flow rather than guessing them.");

        if (etape["inputs"]?["parameters"] is not JsonObject parametres)
        {
            throw new FlowDefinitionException(
                $"Step '{stepName}' has no inputs.parameters block: it carries no patchable "
                + "parameter. That is the case for control steps (condition, loop, scope), whose "
                + "structure is not changed by a targeted patch.");
        }

        if (!parametres.TryGetPropertyValue(parameterName, out var actuel))
        {
            throw new FlowDefinitionException(
                $"Step '{stepName}' has no '{parameterName}' parameter. Parameters of this step: "
                + $"{string.Join(", ", parametres.Select(p => $"'{p.Key}'"))}. "
                + "A missing parameter is not added by a patch: that would change what the step "
                + "calls, not the value it passes.");
        }

        // La frontiere I1, et elle est VERIFIABLE : le type du noeud existant la tranche.
        if (actuel is JsonObject or JsonArray)
        {
            throw new FlowDefinitionException(
                $"Parameter '{parameterName}' of step '{stepName}' holds a structured value, not "
                + "a simple one. Replacing it would not be a targeted patch but a rewrite of part of "
                + "the flow — which invariant I1 forbids the model. Edit this flow in Power Automate, "
                + "or ask for a composition brick.");
        }

        var ancienne = actuel?.ToJsonString().Trim('"');
        parametres[parameterName] = JsonValue.Create(value);

        return (racine.ToJsonString(), ancienne);
    }

    private static JsonObject Analyser(string? clientData)
    {
        if (string.IsNullOrWhiteSpace(clientData))
        {
            throw new FlowDefinitionException(
                "This flow has no clientdata: its definition is empty. A classic workflow "
                + "(category 0) or a business process flow carries none — only modern cloud flows "
                + "have one.");
        }

        try
        {
            return JsonNode.Parse(clientData) as JsonObject
                ?? throw new FlowDefinitionException("This flow's clientdata is not a JSON object.");
        }
        catch (JsonException ex)
        {
            throw new FlowDefinitionException($"This flow's clientdata is not readable JSON: {ex.Message}");
        }
    }

    private static JsonNode? Trouver(JsonNode definition, string stepName) =>
        (definition["actions"] as JsonObject)?[stepName] ?? (definition["triggers"] as JsonObject)?[stepName];

    private static string Enumerer(JsonNode definition)
    {
        var noms = (definition["actions"] as JsonObject ?? []).Select(a => a.Key)
            .Concat((definition["triggers"] as JsonObject ?? []).Select(t => t.Key))
            .ToList();

        return noms.Count == 0 ? "none" : string.Join(", ", noms.Select(n => $"'{n}'"));
    }

    private static IReadOnlyList<FlowStep> LireEtapes(JsonNode? bloc)
    {
        if (bloc is not JsonObject etapes)
        {
            return [];
        }

        return
        [
            .. etapes.Select(e =>
            {
                var corps = e.Value;
                var hote = corps?["inputs"]?["host"];
                var apiId = hote?["apiId"]?.GetValue<string>();

                return new FlowStep(
                    e.Key,
                    corps?["type"]?.GetValue<string>() ?? "inconnu",
                    corps?["kind"]?.GetValue<string>(),
                    apiId is null ? null : apiId[(apiId.LastIndexOf('/') + 1)..],
                    hote?["operationId"]?.GetValue<string>(),
                    LireParametres(corps?["inputs"]?["parameters"]),
                    [.. (corps?["runAfter"] as JsonObject ?? []).Select(r => r.Key)]);
            })
        ];
    }

    /// <summary>
    /// Les paramètres SCALAIRES seulement : ce sont exactement ceux que <c>PatchParameter</c>
    /// accepte. Rendre les autres laisserait croire qu'ils sont modifiables.
    /// </summary>
    private static IReadOnlyDictionary<string, string> LireParametres(JsonNode? bloc)
    {
        if (bloc is not JsonObject parametres)
        {
            return new Dictionary<string, string>();
        }

        return parametres
            .Where(p => p.Value is not (JsonObject or JsonArray))
            .ToDictionary(p => p.Key, p => p.Value?.ToJsonString().Trim('"') ?? string.Empty, StringComparer.Ordinal);
    }
}
