using System.Text;
using System.Text.RegularExpressions;

namespace D365ConsultantAgent.Mcp.Telemetry;

/// <summary>
/// Traduit une exception non gouvernée en message exploitable par le consultant (#60).
///
/// <para><b>Le défaut corrigé.</b> Le 30/07/2026, en jouant le parcours d'installation du runner,
/// deux pannes très différentes — une base de contrôle injoignable, puis une table absente du
/// schéma — remontaient au client MCP sous le même libellé : « An error occurred invoking
/// 'get_webresource'. » La cause réelle restait dans la sortie d'erreur du serveur, que le client
/// n'affiche pas. Un consultant n'avait donc aucun moyen d'agir.</para>
///
/// <para><b>Ce qui est rendu.</b> La chaîne des causes, du plus général au plus précis, car c'est
/// la dernière qui nomme le problème : « Failed to connect to … » ne dit rien, « Timeout during
/// connection attempt » dit tout. Les refus de gouvernance ne passent pas ici : ils lèvent déjà une
/// <c>McpException</c> soigneusement rédigée, et l'écraser serait une régression.</para>
/// </summary>
public static class ToolFailure
{
    private const int MaxLength = 600;

    /// <summary>
    /// Segments de chaîne de connexion à ne jamais laisser sortir. Un message d'erreur ne devrait
    /// pas en contenir, mais il traverse ici sans qu'on sache d'où il vient : le filet coûte une
    /// expression régulière et évite qu'une bibliothèque bavarde ne publie un secret.
    /// </summary>
    private static readonly Regex Secrets = new(
        @"(?i)\b(password|pwd|secret|client[_ -]?secret|accountkey|sharedaccesskey|token|apikey)\s*=\s*[^;,\s]+",
        RegexOptions.Compiled);

    /// <summary>
    /// Rend la <b>chaîne des causes seule</b>, sans nommer le tool : le SDK préfixe déjà sa réponse
    /// par « An error occurred invoking '&lt;tool&gt;': ». Le nommer une seconde fois donnait un
    /// message qui se répétait — constaté en vérifiant ce correctif sur la panne qui l'avait motivé.
    /// </summary>
    public static string Describe(Exception exception)
    {
        var message = new StringBuilder();

        var causes = new List<string>();
        for (var current = exception; current is not null && causes.Count < 3; current = current.InnerException)
        {
            var texte = Redact(current.Message).Trim();
            // Une cause qui répète la précédente n'apprend rien — les enveloppes d'EF Core et de
            // Npgsql recopient souvent le message de l'exception qu'elles portent.
            if (texte.Length > 0 && !causes.Contains(texte))
            {
                causes.Add(texte);
            }
        }

        message.Append(causes.Count == 0 ? exception.GetType().Name : string.Join(" — ", causes));

        var rendu = message.ToString();
        return rendu.Length <= MaxLength ? rendu : rendu[..MaxLength] + "…";
    }

    private static string Redact(string message) => Secrets.Replace(message, "$1=***");
}
