using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

/// <summary>
/// Les tools qui exigent une <b>copie de travail</b> sur la machine, et ce qu'on en fait quand
/// l'hôte n'en a pas (#89).
///
/// <para><b>Le défaut, vécu le 11/08/2026.</b> Le serveur hébergé annonçait ses 61 tools, dont
/// <c>create_plugin_branch</c>, <c>commit_files</c> et <c>build_plugin</c> — alors qu'il n'a ni git
/// ni SDK. Un consultant ayant les <b>deux</b> connecteurs (hébergé + runner) voit chaque nom en
/// double ; son agent a appelé la version hébergée, reçu « git is unavailable », et en a conclu
/// qu'il fallait passer par des commandes git manuelles, c'est-à-dire <b>hors gouvernance</b>. Le
/// message était exact et inutile : il nommait ce qui manque à la machine, jamais le fait que le
/// même tool existe sur le runner.</para>
///
/// <para><b>La règle appliquée ici est celle du runner, enfin symétrique.</b> Le mode runner a été
/// rendu honnête le 30/07 : « annoncer des tools qui tomberaient à l'appel serait pire que ne pas
/// les avoir — le consultant ne le découvrirait qu'au milieu d'un ticket ». C'est exactement ce qui
/// vient d'arriver, dans l'autre sens.</para>
///
/// <para><b>Deux barrières plutôt qu'une, et ce n'est pas de la ceinture-bretelles.</b> La liste
/// cache le tool — un agent ne peut pas choisir ce qu'il ne voit pas. Le refus, lui, protège le cas
/// où la liste a été mise en cache par le client <b>avant</b> ce correctif : c'est le scénario le
/// plus probable les premiers jours, et c'est précisément celui d'un client MCP qui fige sa liste
/// (#81). Le refus nomme alors le remède, ce que « git is unavailable » ne faisait pas.</para>
/// </summary>
public static class LocalWorkToolGate
{
    /// <summary>
    /// Les tools servis par <c>PluginBuildTools</c> et <c>SolutionUnpackTools</c> : tous supposent
    /// un dépôt cloné sur la machine qui exécute le serveur.
    /// </summary>
    public static readonly IReadOnlySet<string> ToolNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "create_plugin_branch",
        "scaffold_plugin",
        "scaffold_webresource",
        "commit_files",
        "build_plugin",
        "run_unit_tests",
        "unpack_to_git",

        // Oublie le 11/08, paye le 15/08 en livrant le ticket 201 (#102). `deploy_plugin` COMPILE
        // avant d'enregistrer : sur un hote sans git ni SDK, sa promesse est intenable et l'appel
        // se termine toujours par le meme refus. Il n'a rien a faire dans la liste annoncee ici.
        "deploy_plugin",
    };

    /// <summary>
    /// Ce qu'il faut faire A LA PLACE, quand la reponse n'est pas « appelez le meme tool sur le
    /// runner ».
    ///
    /// <para><c>deploy_plugin</c> est le seul cas : l'enregistrement d'une assembly exige le secret
    /// Dataverse du client, que le poste consultant n'a pas — c'est bien ici qu'il doit se faire.
    /// La marche a suivre est donc en deux temps, sur deux machines : compiler sur le runner, puis
    /// enregistrer ici l'artefact produit. Un refus qui ne dirait que « pas ici » enverrait le
    /// consultant chercher une solution qui n'existe pas.</para>
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> Remedes =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["deploy_plugin"] =
                "'deploy_plugin' compiles BEFORE registering, and this instance has neither git nor a "
                + ".NET SDK. Deployment happens in two steps, on two machines: (1) `build_plugin` on the "
                + "consultant's **local runner** produces the assembly and archives it as an artifact — "
                + "its result carries `assemblyArtifactRef`; (2) `upsert_plugin_assembly` HERE, with that "
                + "`artifactRef`, registers the assembly in the environment. The split is deliberate: the "
                + "workstation compiles, but only the server holds the client's Dataverse secret.",
        };

    /// <summary>
    /// Le refus. Il dit trois choses dans cet ordre : ce tool n'est pas exécutable ICI, il l'est
    /// sur le runner, et n'essayez pas de le contourner à la main.
    /// </summary>
    public static string Refusal(string toolName) =>
        Remedes.TryGetValue(toolName, out var remede)
            ? remede
            : $"'{toolName}' cannot run on the hosted server: it needs a git working copy of the "
        + "repository and a .NET SDK, which this instance does not have. The SAME tool exists on the "
        + "consultant's **local runner** (MCP server `d365agent-runner`) — call it there. "
        + "Do not substitute hand-run git or dotnet commands: their result never reaches the audit "
        + "journal, and the assembly they produce is deployable by no tool.";

    /// <summary>Retire de la liste annoncée ce que cet hôte ne sait pas faire.</summary>
    public static McpRequestFilter<ListToolsRequestParams, ListToolsResult> CreateListFilter() =>
        next => async (context, cancellationToken) =>
        {
            var result = await next(context, cancellationToken);
            result.Tools = result.Tools.Where(t => !ToolNames.Contains(t.Name)).ToList();
            return result;
        };

    /// <summary>Refuse l'appel en nommant le remède, pour un client dont la liste est périmée.</summary>
    public static McpRequestFilter<CallToolRequestParams, CallToolResult> CreateCallFilter() =>
        next => (context, cancellationToken) =>
        {
            var name = context.Params?.Name;
            if (name is not null && ToolNames.Contains(name))
            {
                throw new McpException(Refusal(name));
            }

            return next(context, cancellationToken);
        };
}
