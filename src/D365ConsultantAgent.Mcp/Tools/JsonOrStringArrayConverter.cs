using System.Text.Json;
using System.Text.Json.Serialization;

namespace D365ConsultantAgent.Mcp.Tools;

/// <summary>
/// Accepte un tableau d'objets <b>ou</b> une chaîne qui en contient un.
///
/// <para><b>Pourquoi cette tolérance.</b> Les clients MCP ne sérialisent pas les arguments
/// imbriqués de la même façon : certains envoient le tableau tel quel, d'autres une chaîne JSON.
/// Un client dont la liste d'outils date d'avant l'ajout du paramètre passe forcément par la
/// seconde forme, faute de schéma pour la première. Constaté le 03/08/2026 en enregistrant le
/// premier step à image : le serveur était à jour, le client avait un schéma en cache, et l'appel
/// échouait sur « The JSON value could not be converted ».</para>
///
/// <para>Refuser aurait été défendable en théorie et inutilisable en pratique — un tool ne doit pas
/// dépendre de la façon dont son appelant emballe ses arguments. La tolérance s'arrête là : le
/// contenu, lui, est validé normalement, et une chaîne qui ne contient pas un tableau échoue.</para>
/// </summary>
public sealed class JsonOrStringArrayConverter<T> : JsonConverter<T[]?>
{
    public override T[]? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.String)
        {
            return JsonSerializer.Deserialize<T[]>(ref reader, Sans(options));
        }

        var brut = reader.GetString();
        return string.IsNullOrWhiteSpace(brut) ? null : JsonSerializer.Deserialize<T[]>(brut!, Sans(options));
    }

    public override void Write(Utf8JsonWriter writer, T[]? value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value, Sans(options));

    /// <summary>
    /// Les mêmes options, <b>privées de ce convertisseur</b> : le réutiliser tel quel pour lire le
    /// contenu rappellerait ce même code sur le tableau, indéfiniment.
    /// </summary>
    private static JsonSerializerOptions Sans(JsonSerializerOptions options)
    {
        var copie = new JsonSerializerOptions(options);
        for (var i = copie.Converters.Count - 1; i >= 0; i--)
        {
            if (copie.Converters[i] is JsonOrStringArrayConverter<T>)
            {
                copie.Converters.RemoveAt(i);
            }
        }

        return copie;
    }
}
