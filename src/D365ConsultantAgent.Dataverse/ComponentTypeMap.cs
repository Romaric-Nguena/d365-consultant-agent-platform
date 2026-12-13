namespace D365ConsultantAgent.Dataverse;

/// <summary>
/// Whitelist of component types D365ConsultantAgent can manage (write scope of cadrage §3.3) and
/// readable names for arbitrary Dataverse component type codes in dependency reports.
/// </summary>
public static class ComponentTypeMap
{
    /// <summary>Semantic name → Dataverse component type code (solutioncomponent.componenttype).</summary>
    private static readonly IReadOnlyDictionary<string, int> Supported = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
    {
        ["table"] = 1,
        ["column"] = 2,
        ["relationship"] = 10,
        ["optionset"] = 9,
        ["view"] = 26,
        ["form"] = 60,
        ["webresource"] = 61,
        // F-502 : les steps enregistrés par le pipeline plugins rejoignent la FIX du ticket.
        ["pluginstep"] = 92,
        // #66 — l'assembly rejoint la FIX **avec** ses steps. Jusqu'au 03/08/2026 seul le step y
        // allait : la solution partait donc avec des steps désignant un type de plugin absent, et
        // l'import chez le client aurait échoué. Ouvrir la portée d'écriture est ici sans effet de
        // bord : le pipeline crée déjà l'assembly dans l'environnement (`upsert_plugin_assembly`),
        // la faire voyager achève la même action au lieu de la laisser à moitié faite.
        //
        // ⚠️ Le type de plugin (90) n'est PAS dans cette liste, et ne doit pas y revenir : il
        // voyage AVEC son assembly et ne s'ajoute pas isolément. Dataverse refuse l'ajout direct
        // (« Entity 'pluginassembly' With Id = <id du type> Does Not Exist », constaté le
        // 03/08/2026 sur env-test2 — message trompeur, la cause est le geste, pas l'identifiant).
        // Mesuré le même jour : après le seul ajout de l'assembly, les deux lignes de dépendance
        // sur le type ont disparu du rapport. L'entrée 90 reste dans `Names`, pour LIRE.
        ["pluginassembly"] = 91,
        // ⚠️ 10355 n'est PAS `appaction` : la plateforme l'interprète comme `appactionmigration`,
        // constaté le 29/07/2026 en jouant T4 (« Cannot add appactionmigration ... because it does
        // not exist »). Le code exact d'`appaction` reste inconnu, et il n'a plus à être connu :
        // les commandes rejoignent désormais leur FIX par le paramètre `SolutionUniqueName` de la
        // requête d'écriture, où c'est la plateforme qui choisit le type. L'entrée est conservée
        // pour LIRE un composant déjà rattaché de ce type, jamais pour en rattacher un.
        ["appactionmigration"] = 10355,
    };

    private static readonly IReadOnlyDictionary<int, string> Names = new Dictionary<int, string>
    {
        [1] = "table",
        [2] = "column",
        [9] = "optionset",
        [10] = "relationship",
        [20] = "role",
        [26] = "view",
        [29] = "workflow",
        [59] = "chart",
        [60] = "form",
        [61] = "webresource",
        [62] = "sitemap",
        [90] = "plugintype",
        [91] = "pluginassembly",
        [92] = "pluginstep",
        // 93 : l'image d'un step. Vue pour la premiere fois le 03/08/2026 dans le rapport de
        // dependances de T5b, sous la forme illisible « type_93 » — un composant qu'on venait
        // d'apprendre a ecrire et que le rapport ne savait pas nommer.
        [93] = "pluginstepimage",
    };

    public static IReadOnlyCollection<string> SupportedNames => Supported.Keys.ToArray();

    /// <summary>Maps a semantic type name to its code. Unsupported names are refused (write scope).</summary>
    public static int ToCode(string componentType)
    {
        if (componentType is not null && Supported.TryGetValue(componentType.Trim(), out var code))
        {
            return code;
        }

        throw new ArgumentException(
            $"Unsupported component type '{componentType}'. Supported: {string.Join(", ", Supported.Keys)}.",
            nameof(componentType));
    }

    /// <summary>Best-effort readable name for any component type code (dependency reports).</summary>
    public static string ToName(int code) => Names.TryGetValue(code, out var name) ? name : $"type_{code}";
}
