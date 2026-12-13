using System.ComponentModel;
using System.Reflection;
using D365ConsultantAgent.Jobs;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

[McpServerToolType]
public sealed class ServerInfoTools
{
    [McpServerTool(Name = "get_server_info")]
    [Description("Returns the D365ConsultantAgent MCP server identity, BUILD stamp, exposed tool COUNT, supported transports, and the LOCAL capabilities of the machine it runs on (dotnet SDK, net462 reference assemblies, git, pac). Call it before a plugin build: it says what this host can actually do, and what to install if something is missing, instead of letting the build fail later. Compare toolCount with the number of D365ConsultantAgent tools YOU can see: an MCP client lists tools once, at connection, and never re-reads them — so after a D365ConsultantAgent update a freshly delivered tool exists on the server and stays invisible to you. If the counts differ, reconnect the MCP server before concluding a tool does not exist.")]
    public static ServerInfoResult GetServerInfo()
    {
        // Proposition #38 : un runner distribué doit pouvoir répondre « voici ce que ce poste sait
        // faire » AVANT qu'un tool n'échoue. Cela sert aussi l'agent, qui cesse de tenter un build
        // voué à l'échec sur le serveur hébergé (alerte #8).
        var capabilities = RunnerCapabilities.Probe();

        return new ServerInfoResult(
            Name: "d365agent",
            Version: McpAppFactory.ServerVersion,
            Transports: ["stdio", "streamable-http"],
            Description: "D365ConsultantAgent — Dataverse ALM MCP server (control plane)",
            Capabilities: capabilities,
            CanBuildPlugins: capabilities
                .Where(c => c.Name is "dotnet" or "net462-reference-assemblies")
                .All(c => c.Available),
            BuildTimestampUtc: BuildStamp(),
            ToolCount: ToolSurface.CountFor(RunnerCapabilities.HasGit));
    }

    /// <summary>
    /// L'instant de compilation, embarqué dans l'assembly (#103). <c>null</c> si l'attribut manque
    /// — un hôte compilé autrement ne doit pas faire échouer la lecture.
    /// </summary>
    private static string? BuildStamp() =>
        typeof(ServerInfoTools).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "BuildTimestampUtc")?.Value;
}

/// <summary>
/// Identité du serveur et capacités **du poste qui l'exécute**. <c>CanBuildPlugins</c> résume la
/// seule question qui décide de la marche à suivre : ce serveur peut-il compiler un plugin, ou
/// faut-il passer par un poste consultant ?
/// </summary>
public sealed record ServerInfoResult(
    string Name,
    string Version,
    string[] Transports,
    string Description,
    IReadOnlyList<RunnerCapability> Capabilities,
    bool CanBuildPlugins,
    /// <summary>
    /// Instant de compilation de CE binaire (#103). C'est ce qui rend un deploiement observable :
    /// « 0.1.0 » etait fige dans le code depuis le premier jour et ne disait donc rien.
    /// </summary>
    string? BuildTimestampUtc = null,
    /// <summary>
    /// Le nombre de tools que cet hote ANNONCE. A comparer avec ce que l'agent voit : un client MCP
    /// liste les outils une fois, a la connexion, et ne les relit jamais. Un ecart signifie
    /// « reconnecte-toi », pas « le tool n'existe pas ».
    /// </summary>
    int ToolCount = 0);
