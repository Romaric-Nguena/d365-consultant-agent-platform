using System.Text.Json;

namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Ce dont une application canvas dépend : ses connecteurs et ses tables.
/// </summary>
/// <param name="Unrecognised">
/// Renseigné quand le JSON était présent mais que rien n'y a été reconnu. C'est le point important :
/// une liste vide et une forme non comprise se ressemblent, et les confondre ferait conclure
/// « cette app ne dépend de rien » — exactement le genre de réponse vraie qui laisse conclure faux.
/// </param>
public sealed record CanvasAppDependencies(
    IReadOnlyList<string> Connectors,
    IReadOnlyList<string> Tables,
    string? Unrecognised = null);

/// <summary>
/// Lit les dépendances d'une application canvas à partir des colonnes <c>connectionreferences</c> et
/// <c>databasereferences</c> de la table <c>canvasapp</c>.
///
/// <para><b>Pourquoi une lecture défensive plutôt qu'un modèle typé.</b> Ces deux colonnes sont des
/// <c>Memo</c> contenant du JSON dont Microsoft ne documente pas le schéma — la page de référence de
/// <c>canvasapp</c> les décrit seulement comme « the connection references of the application ». Un
/// modèle typé déduit d'un échantillon casserait au premier connecteur d'une forme differente, et il
/// casserait <b>en silence</b>, en rendant une liste vide. On parcourt donc l'arbre et on ramasse ce
/// qu'on reconnaît, où qu'il soit ; ce qui n'est pas reconnu est <b>dit</b>, pas tu.</para>
/// </summary>
public static class CanvasAppDependencyReader
{
    /// <summary>Propriétés qui portent un nom de connecteur lisible, par ordre de préférence.</summary>
    private static readonly string[] NomsDeConnecteur = ["displayName", "displayname"];

    /// <summary>Propriétés qui portent l'identité d'une table.</summary>
    private static readonly string[] NomsDeTable = ["logicalName", "logicalname", "entitySetName", "entitySetname"];

    public static CanvasAppDependencies Read(string? connectionReferencesJson, string? databaseReferencesJson)
    {
        var connecteurs = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var tables = new SortedSet<string>(StringComparer.OrdinalIgnoreCase);
        var illisible = new List<string>();

        Ramasser(connectionReferencesJson, "connectionreferences", connecteurs, tables, illisible);
        Ramasser(databaseReferencesJson, "databasereferences", connecteurs, tables, illisible);

        var rien = connecteurs.Count == 0 && tables.Count == 0;
        string? motif = null;

        if (illisible.Count > 0)
        {
            motif = string.Join(" ", illisible);
        }
        else if (rien && (Renseigne(connectionReferencesJson) || Renseigne(databaseReferencesJson)))
        {
            var taille = (connectionReferencesJson?.Length ?? 0) + (databaseReferencesJson?.Length ?? 0);
            motif = $"The app does carry dependencies ({taille} characters of JSON), but their shape "
                + "was not recognised: neither a connector nor a table could be extracted. Do not "
                + "conclude that the app depends on nothing — open it in Power Apps Studio to settle "
                + "it.";
        }

        return new CanvasAppDependencies([.. connecteurs], [.. tables], motif);
    }

    private static bool Renseigne(string? json) => !string.IsNullOrWhiteSpace(json) && json.Trim() is not ("{}" or "[]" or "null");

    private static void Ramasser(
        string? json, string colonne, SortedSet<string> connecteurs, SortedSet<string> tables, List<string> illisible)
    {
        if (!Renseigne(json))
        {
            return;
        }

        try
        {
            using var document = JsonDocument.Parse(json!);
            Parcourir(document.RootElement, connecteurs, tables);
        }
        catch (JsonException ex)
        {
            // Un JSON invalide se dit. Le taire rendrait une liste vide indiscernable d'une absence
            // de dependances.
            illisible.Add($"Column {colonne} is not readable JSON ({ex.Message}).");
        }
    }

    private static void Parcourir(JsonElement element, SortedSet<string> connecteurs, SortedSet<string> tables)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var propriete in element.EnumerateObject())
                {
                    if (propriete.Value.ValueKind == JsonValueKind.String)
                    {
                        if (NomsDeConnecteur.Contains(propriete.Name, StringComparer.Ordinal))
                        {
                            Ajouter(connecteurs, propriete.Value.GetString());
                        }
                        else if (NomsDeTable.Contains(propriete.Name, StringComparer.Ordinal))
                        {
                            Ajouter(tables, propriete.Value.GetString());
                        }
                        else if (propriete.Name is "id" or "apiId" && propriete.Value.GetString() is { } chemin
                            && chemin.Contains("/apis/", StringComparison.OrdinalIgnoreCase))
                        {
                            // « /providers/Microsoft.PowerApps/apis/shared_office365 » : le dernier
                            // segment est le connecteur, et c'est souvent la seule trace lisible.
                            Ajouter(connecteurs, chemin[(chemin.LastIndexOf('/') + 1)..]);
                        }
                    }

                    Parcourir(propriete.Value, connecteurs, tables);
                }

                break;

            case JsonValueKind.Array:
                foreach (var item in element.EnumerateArray())
                {
                    Parcourir(item, connecteurs, tables);
                }

                break;
        }
    }

    private static void Ajouter(SortedSet<string> cible, string? valeur)
    {
        if (!string.IsNullOrWhiteSpace(valeur))
        {
            cible.Add(valeur.Trim());
        }
    }
}
