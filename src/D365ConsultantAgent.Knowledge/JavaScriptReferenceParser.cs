using System.Text.RegularExpressions;

namespace D365ConsultantAgent.Knowledge;

/// <summary>Ce qu'un fichier JavaScript client dit du modèle Dataverse.</summary>
public sealed record ParsedJavaScript(
    IReadOnlyList<string> Functions,
    IReadOnlyList<string> Columns,
    IReadOnlyList<string> Tables);

/// <summary>
/// Extrait d'un script les <b>références</b> au modèle Dataverse — pas sa syntaxe (#58, décision du
/// 30/07/2026).
///
/// <para><b>Pourquoi pas un vrai parseur.</b> La question de diagnostic est « quel script touche la
/// colonne X ? », et elle se répond par des références, pas par un arbre syntaxique. Un analyseur
/// JavaScript complet coûterait une dépendance et beaucoup de code pour répondre à une question que
/// personne ne pose. Surtout, il <b>prétendrait à une exactitude</b> qu'il n'aurait pas sur du code
/// minifié ou généré, là où des expressions régulières sont honnêtes sur leur approximation.</para>
///
/// <para><b>Le trou que cela comble.</b> Jusqu'ici <c>index_code_repos</c> ne lisait que le
/// <c>.cs</c> — le JavaScript était invisible des trois côtés : jamais poussé au dépôt, absent de
/// l'index, illisible depuis Dataverse. <c>get_webresource</c> a levé le troisième le 30/07 ; ceci
/// lève le deuxième.</para>
///
/// <para><b>Le sens de l'erreur est assumé</b> : on préfère une référence de trop — un nom logique
/// cité dans un commentaire — à une référence manquée. Une piste inutile se écarte d'un coup d'œil ;
/// une piste absente ne se remarque jamais.</para>
/// </summary>
public static class JavaScriptReferenceParser
{
    /// <summary>Cibles explicites : c'est là que le script touche vraiment une colonne.</summary>
    private static readonly Regex Accessors = new(
        @"\bget(?:Attribute|Control)\s*\(\s*[""']([A-Za-z0-9_]+)[""']",
        RegexOptions.Compiled);

    /// <summary>
    /// Nom logique Dataverse : préfixe d'éditeur, souligné, puis le nom. Volontairement large —
    /// restreindre aux préfixes connus obligerait l'index à connaître les éditeurs de chaque client.
    /// </summary>
    private static readonly Regex LogicalNames = new(
        @"\b([a-z][a-z0-9]{1,9}_[a-z][a-z0-9_]{2,})\b",
        RegexOptions.Compiled);

    /// <summary>Les trois façons d'écrire une fonction que l'on rencontre dans une web resource.</summary>
    private static readonly Regex Functions = new(
        @"function\s+([A-Za-z_$][\w$]*)\s*\(|\b([A-Za-z_$][\w$]*)\s*[:=]\s*function\s*\(",
        RegexOptions.Compiled);

    /// <summary>Tables Dataverse citées par une requête OData (<c>Xrm.WebApi</c>).</summary>
    private static readonly Regex WebApiEntities = new(
        @"\b(?:retrieveMultipleRecords|retrieveRecord|createRecord|updateRecord|deleteRecord)\s*\(\s*[""']([A-Za-z0-9_]+)[""']",
        RegexOptions.Compiled);

    public static ParsedJavaScript Parse(string javascript)
    {
        if (string.IsNullOrWhiteSpace(javascript))
        {
            return new ParsedJavaScript([], [], []);
        }

        var fonctions = Functions.Matches(javascript)
            .Select(m => m.Groups[1].Success ? m.Groups[1].Value : m.Groups[2].Value)
            .Where(n => n.Length > 0)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var tables = WebApiEntities.Matches(javascript)
            .Select(m => m.Groups[1].Value)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // Les cibles d'accesseur d'abord : ce sont les references certaines. Les noms logiques
        // glanes ailleurs viennent ensuite, sans doublon — une colonne lue par getAttribute ET citee
        // dans un commentaire ne doit apparaitre qu'une fois.
        var colonnes = Accessors.Matches(javascript)
            .Select(m => m.Groups[1].Value)
            .Concat(LogicalNames.Matches(javascript).Select(m => m.Groups[1].Value))
            .Where(n => !tables.Contains(n, StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new ParsedJavaScript(fonctions, colonnes, tables);
    }
}
