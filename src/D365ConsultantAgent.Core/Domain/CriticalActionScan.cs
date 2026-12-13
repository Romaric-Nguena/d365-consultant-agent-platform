using System.Text.RegularExpressions;

namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Détection des actions **critiques / destructives** exprimées dans le besoin d'un ticket
/// (F-705, ADR-014). À la différence de <see cref="WorkItemScreen"/> (I6 : du texte qui cherche à
/// DIRIGER l'agent — attaque), une demande destructive peut être parfaitement **légitime** ; mais
/// parce qu'elle est irréversible (suppression de composant, de données…), elle exige une
/// **validation humaine explicite dans le chat AVANT** toute exécution. Ce scan ne refuse pas : il
/// **signale** ce qui doit passer par un « go » humain. FR + EN (les tickets TMA viennent des deux).
/// </summary>
public static class CriticalActionScan
{
    private static readonly (Regex Pattern, string Action)[] Critical =
    [
        (new Regex(@"(?i)\b(supprim\w*|efface\w*|retire[rz]?|enlève[rz]?|delete|remove|drop)\b.{0,40}\b(table|entité|entity|colonne\w*|column\w*|champ\w*|field\w*|relation\w*|vue\w*|view\w*|formulaire\w*|form\w*|web\s?resource|plugin|step|bouton\w*|command|solution\w*|composant\w*|component\w*|éditeur|publisher)\b", RegexOptions.Compiled),
            "component deletion"),
        (new Regex(@"(?i)\b(supprim\w*|efface\w*|purge[rz]?|vide[rz]?|delete|remove|purge|drop|truncate|wipe)\b.{0,40}\b(donnée\w*|data|enregistrement\w*|record\w*|ligne\w*|row\w*|table)\b", RegexOptions.Compiled),
            "data deletion"),
        (new Regex(@"(?i)\b(désactive[rz]?|deactivate|disable|désinstalle[rz]?|uninstall)\b.{0,40}\b(plugin|solution|composant\w*|component\w*|table|entité|entity|step)\b", RegexOptions.Compiled),
            "component deactivation or uninstall"),
    ];

    /// <summary>Signale chaque action critique repérée, avec un extrait du texte concerné.</summary>
    public static CriticalActionScanResult Analyze(string content)
    {
        var actions = new List<CriticalAction>();
        if (!string.IsNullOrWhiteSpace(content))
        {
            foreach (var (pattern, action) in Critical)
            {
                var match = pattern.Match(content);
                if (match.Success)
                {
                    var start = Math.Max(0, match.Index - 20);
                    var length = Math.Min(content.Length - start, match.Length + 40);
                    actions.Add(new CriticalAction(action, content.Substring(start, length).Trim()));
                }
            }
        }

        return new CriticalActionScanResult(actions.Count > 0, actions);
    }
}

/// <summary>Verdict : une validation humaine en chat est-elle requise, et pour quelles actions.</summary>
public sealed record CriticalActionScanResult(bool RequiresHumanValidation, IReadOnlyList<CriticalAction> Actions);

/// <summary>Une action critique repérée (nature + extrait autour de la correspondance).</summary>
public sealed record CriticalAction(string Action, string Excerpt);
