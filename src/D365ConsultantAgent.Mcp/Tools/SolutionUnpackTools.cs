using System.ComponentModel;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

/// <summary>
/// Le depaquetage d'une FIX, isole des autres tools de livraison — parce qu'il ne s'execute pas au
/// meme endroit qu'eux.
///
/// <para>`pac` et un disque sont necessaires ; le serveur heberge n'a ni l'un ni l'autre (mesure
/// par <c>get_server_info</c> le 03/08/2026). Ce tool appartient donc au <b>poste du consultant</b>,
/// comme la compilation (ADR-016), tandis qu'`export_solution` et `publish_customizations`
/// demandent une connexion Dataverse et restent sur le connecteur heberge.</para>
///
/// <para>Les separer n'est pas cosmetique : tant qu'ils partageaient une classe, exposer le
/// depaquetage sur le poste y trainait `publish_customizations`, qui n'y trouve pas Dataverse et
/// faisait echouer la resolution du tool entier.</para>
/// </summary>
[McpServerToolType]
public sealed class SolutionUnpackTools
{
    private readonly ISolutionSnapshotService _snapshots;

    public SolutionUnpackTools(ISolutionSnapshotService snapshots) => _snapshots = snapshots;

    [McpServerTool(Name = "unpack_to_git")]
    [Description("Unpacks the run's FIX (pac CLI source format) and commits it under tickets/<workItem>/<label> in the client's customizations repo. Needs pac and git, so it runs on the CONSULTANT MACHINE: pass artifactRef with the reference returned by export_solution on the hosted connector, and this tool unpacks that exact archive instead of exporting again. Without artifactRef it exports first, which requires a Dataverse connection on this host. Label: after (default) or before. Requires an approved plan (runId + planHash).")]
    public Task<SolutionSnapshotResult> UnpackToGitAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Snapshot label: before or after. Defaults to after.")] string label = "after",
        [Description("Artifact reference of an already exported FIX (from export_solution). Omit to export from this host.")] string? artifactRef = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _snapshots.SnapshotAsync(id, label, artifactRef, cancellationToken));
    }

    private static async Task<T> ExecuteAsync<T>(string runId, Func<Guid, Task<T>> operation)
    {
        if (!Guid.TryParse(runId, out var id))
        {
            throw new McpException($"'{runId}' is not a valid run id (GUID expected).");
        }

        try
        {
            return await operation(id);
        }
        catch (Exception ex) when (ex is RunNotFoundException
            or InvalidOperationException
            or DataverseGatewayException
            or TimeoutException
            or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }
}
