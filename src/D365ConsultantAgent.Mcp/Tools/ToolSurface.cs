using System.Reflection;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

/// <summary>
/// Combien de tools cet hôte annonce, et lesquels (#103).
///
/// <para><b>Le défaut.</b> Un client MCP liste les outils <b>une fois</b>, à la connexion, et ne les
/// relit jamais. Après une mise à jour de D365ConsultantAgent, un tool fraîchement livré existe donc sur le
/// serveur et reste invisible pour tous les agents déjà connectés — sans qu'aucun message ne le
/// dise. Vécu le 15/08/2026 : <c>create_work_item</c> était déployé et en ligne, absent du
/// catalogue de la session en cours, et il a fallu interroger le connecteur en direct pour s'en
/// servir. Le protocole prévoit bien <c>notifications/tools/list_changed</c>, mais notre transport
/// Streamable HTTP est <b>sans état</b> : aucune connexion persistante ne permet de la pousser.</para>
///
/// <para><b>Ce qu'on peut faire à la place.</b> Rendre l'écart <b>observable</b> : l'hôte dit
/// combien de tools il expose, l'agent compare avec ce qu'il voit, et un écart devient une
/// instruction claire — reconnecte-toi — au lieu d'une conclusion fausse : « D365ConsultantAgent ne sait pas
/// faire ça ».</para>
/// </summary>
public static class ToolSurface
{
    /// <summary>
    /// Les noms de tous les tools déclarés dans cet assembly, gate locale non appliquée.
    /// </summary>
    public static IReadOnlyList<string> AllNames { get; } = typeof(ToolSurface).Assembly
        .GetTypes()
        .Where(t => t.GetCustomAttribute<McpServerToolTypeAttribute>() is not null)
        .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.Static))
        .Select(m => m.GetCustomAttribute<McpServerToolAttribute>())
        .Where(a => a is not null)
        .Select(a => a!.Name)
        .Where(n => !string.IsNullOrWhiteSpace(n))
        .Select(n => n!)
        .Distinct(StringComparer.Ordinal)
        .OrderBy(n => n, StringComparer.Ordinal)
        .ToList();

    /// <summary>
    /// Le nombre réellement annoncé par cet hôte : sans git, les tools qui exigent une copie de
    /// travail sont retirés de <c>tools/list</c> (#89, #102). Compter sans en tenir compte
    /// annoncerait un écart permanent au consultant, et l'avertissement deviendrait du bruit.
    /// </summary>
    public static int CountFor(bool hasGit) =>
        hasGit ? AllNames.Count : AllNames.Count(n => !LocalWorkToolGate.ToolNames.Contains(n));
}
