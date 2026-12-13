namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Le nom d'une classe d'étape <b>est</b> son enregistrement.
///
/// <para><c>contoso_expense/PostDelete.cs</c> ne peut désigner qu'une chose : Delete / PostOperation
/// sur <c>contoso_expense</c>. C'est le bénéfice principal de la structure retenue le 03/08/2026 —
/// l'enregistrement se lit dans l'arbre du code au lieu de se découvrir dans une console — et il ne
/// vaut que si rien ne peut le contredire. D'où cette table unique, partagée par le générateur de
/// code et par la règle qui refuse un enregistrement incohérent.</para>
///
/// <para><b>Pourquoi un nom par étape et non par objectif.</b> Un objectif dans le nom, c'est une
/// étape par objectif : dix objectifs après trois ans de TMA feraient dix invocations du pipeline à
/// chaque écriture, et un ordre d'exécution confié au <i>rank</i>, invisible. Ici une étape porte
/// tous ses objectifs, dans l'ordre du code.</para>
/// </summary>
public static class PluginStepNaming
{
    /// <summary>Préfixe de classe par stade. <c>PreValidation</c> garde son nom entier : c'est un
    /// stade distinct, hors transaction, et l'abréger en « Pre » le confondrait avec PreOperation.</summary>
    private static readonly IReadOnlyDictionary<string, string> Prefixes =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["PreValidation"] = "PreValidation",
            ["PreOperation"] = "Pre",
            ["PostOperation"] = "Post",
        };

    /// <summary>Messages pour lesquels la convention de nommage s'applique.</summary>
    private static readonly IReadOnlySet<string> Messages =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Create", "Update", "Delete" };

    /// <summary>Le nom de classe attendu, ou <b>null</b> si la combinaison sort de la convention.</summary>
    public static string? ClassNameFor(string stage, string message)
    {
        if (!Prefixes.TryGetValue(stage, out var prefix) || !Messages.Contains(message))
        {
            return null;
        }

        // Casse normalisée : « update » et « Update » doivent produire le même nom de classe.
        var normalise = char.ToUpperInvariant(message[0]) + message[1..].ToLowerInvariant();
        return prefix + normalise;
    }

    /// <summary>
    /// Le message et le stade qu'un nom de classe désigne, ou <b>null</b> s'il n'en désigne aucun.
    ///
    /// <para>Null n'est pas une erreur : une TMA reprend des assemblies existantes, aux classes
    /// nommées librement. On ne contraint que ce qui suit la convention — contraindre le reste
    /// rendrait D365ConsultantAgent inutilisable sur du patrimoine.</para>
    /// </summary>
    public static (string Stage, string Message)? Parse(string? pluginTypeName)
    {
        if (string.IsNullOrWhiteSpace(pluginTypeName))
        {
            return null;
        }

        var nom = pluginTypeName!.Split('.')[^1];
        foreach (var message in Messages)
        {
            foreach (var (stage, prefix) in Prefixes)
            {
                if (string.Equals(nom, prefix + message, StringComparison.OrdinalIgnoreCase))
                {
                    return (stage, message);
                }
            }
        }

        return null;
    }
}
