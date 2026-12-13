namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Garde-fou de lisibilité sur le code écrit dans le dépôt d'un client (#96).
///
/// <para><b>Le défaut, mesuré le 14/08/2026.</b> Après l'intervention d'un agent,
/// <c>RecalculateReimbursementAmount.cs</c> comptait 44 lignes dont <b>une de 6 912 caractères</b> :
/// cinq méthodes bout à bout, sans un retour à la ligne. Le fichier <b>compilait</b>, les tests
/// passaient, la pull request se serait ouverte — et il était inexploitable pour un humain, dans le
/// dépôt d'un client.</para>
///
/// <para><b>Où est la faute.</b> Pas dans l'outil d'écriture, qui écrit ce qu'on lui donne. Mais le
/// produit l'a <b>accepté sans rien dire</b>, alors qu'il sait parfaitement à quoi ressemble du C#
/// bien formé. Même famille que #77 et #85 — le code généré doit rester lisible par un junior — d'un
/// autre ordre de grandeur.</para>
///
/// <para><b>Pourquoi refuser sur C# et seulement avertir ailleurs.</b> Une ligne de 500 caractères
/// n'a aucune justification en C# ; en JavaScript, un fichier <b>minifié</b> en est une, parfaitement
/// légitime pour une web resource. Refuser partout interdirait un cas réel ; avertir partout
/// laisserait passer celui qui compte. La règle suit donc le langage.</para>
/// </summary>
public static class SourceFormatting
{
    /// <summary>
    /// Au-delà, une ligne de code n'a pas été écrite pour être lue. Le seuil est volontairement
    /// large : il ne s'agit pas d'imposer un style, mais d'attraper l'accident.
    /// </summary>
    public const int MaxLineLength = 500;

    private static readonly string[] Refuses = [".cs"];
    private static readonly string[] Surveilles = [".cs", ".js", ".ts", ".json", ".xml"];

    /// <summary>Le constat, ou <c>null</c> quand le fichier est normalement formé.</summary>
    public static string? Inspect(string path, string content)
    {
        if (!Surveilles.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        var lignes = content.Split('\n');
        for (var i = 0; i < lignes.Length; i++)
        {
            var longueur = lignes[i].TrimEnd('\r').Length;
            if (longueur > MaxLineLength)
            {
                return $"{path}: line {i + 1} is {longueur} characters long. "
                    + "The file will compile, and nobody will be able to review it — "
                    + "rewrite it with line breaks and indentation.";
            }
        }

        return null;
    }

    /// <summary>
    /// Ce constat doit-il bloquer l'écriture ? Oui pour du C#, où l'accident n'a aucune contrepartie
    /// légitime ; non ailleurs, où le fichier peut être minifié à dessein.
    /// </summary>
    public static bool IsBlocking(string path) =>
        Refuses.Any(e => path.EndsWith(e, StringComparison.OrdinalIgnoreCase));
}
