using System.ComponentModel;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

/// <summary>
/// FIX delivery tools (behind the central I2 gate): export to the artifact store, Git snapshots
/// (tickets/&lt;WI&gt;/before|after), scoped publish of the FIX content.
/// </summary>
[McpServerToolType]
public sealed class SnapshotTools
{
    private readonly ISolutionSnapshotService _snapshots;
    private readonly IFixPublishService _publish;

    public SnapshotTools(ISolutionSnapshotService snapshots, IFixPublishService publish)
    {
        _snapshots = snapshots;
        _publish = publish;
    }

    [McpServerTool(Name = "export_solution")]
    [Description("Exports the run's FIX solution (unmanaged zip) to the artifact store. Requires an approved plan (runId + planHash).")]
    public Task<SolutionExportResult> ExportAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _snapshots.ExportAsync(id, cancellationToken));
    }

    [McpServerTool(Name = "capture_solution")]
    [Description("Captures an EXISTING solution of the environment by its UNIQUE name (unmanaged zip) into the artifact store, so a client environment can be frozen before a heavy intervention. Read-only for the environment: nothing is created, no component is added anywhere — which is why it does not conflict with the segmented-solution invariant, that one governing what D365ConsultantAgent BUILDS, not what it reads. Use the unique name (no spaces, no accents), not the display name. For the run's own FIX, use export_solution instead. Requires an approved plan (runId + planHash).")]
    public Task<SolutionCaptureResult> CaptureAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("UNIQUE name of the existing solution to capture (not its display name).")] string solutionUniqueName,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _snapshots.CaptureAsync(id, solutionUniqueName, cancellationToken));
    }

    [McpServerTool(Name = "publish_customizations")]
    [Description("Scoped publish of the run's FIX content (its tables and web resources — never a global publish). Requires an approved plan (runId + planHash).")]
    public Task<FixPublishResult> PublishAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _publish.PublishFixAsync(id, cancellationToken));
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
