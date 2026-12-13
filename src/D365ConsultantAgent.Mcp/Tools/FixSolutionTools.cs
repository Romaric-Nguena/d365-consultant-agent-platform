using System.ComponentModel;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

[McpServerToolType]
public sealed class FixSolutionTools
{
    private readonly IFixSolutionService _fixSolutions;

    public FixSolutionTools(IFixSolutionService fixSolutions)
    {
        _fixSolutions = fixSolutions;
    }

    // Write tool: runId + planHash are verified by the central write gate (WriteToolGate,
    // invariant I2) before this method runs — no gate code here by design.
    [McpServerTool(Name = "create_fix_solution")]
    [Description("Creates the FIX container solution for a run: FIX_<prefix>_<workItem>_<slug>, publisher from the client whitelist (profile default when omitted, Dataverse default publisher forbidden). Requires an approved plan (runId + planHash).")]
    public async Task<FixSolutionResult> CreateFixSolutionAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Short snake_case slug describing the fix, e.g. 'delai_relance'.")] string slug,
        [Description("Publisher unique name; defaults to the client profile's default publisher.")] string? publisher = null,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(runId, out var id))
        {
            throw new McpException($"'{runId}' is not a valid run id (GUID expected).");
        }

        try
        {
            return await _fixSolutions.CreateFixSolutionAsync(id, slug, publisher, cancellationToken);
        }
        catch (Exception ex) when (ex is PublisherNotAllowedException
            or ClientProfileMissingException
            or RunNotFoundException
            or DataverseGatewayException
            or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }
}
