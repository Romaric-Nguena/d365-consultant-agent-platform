using System.ComponentModel;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

[McpServerToolType]
public sealed class ApprovalTools
{
    private readonly IApprovalService _approvals;
    private readonly IRunLifecycleService? _runs;

    public ApprovalTools(IApprovalService approvals, IRunLifecycleService? runs = null)
    {
        _approvals = approvals;
        _runs = runs;
    }

    [McpServerTool(Name = "record_approval")]
    [Description("Records a human approval of a plan at gate G1 or G2: the plan JSON is hashed (SHA-256), stored as an artifact and journaled. Write tools are only allowed with a matching plan hash.")]
    public async Task<ApprovalRecord> RecordApprovalAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("Gate: g1 (plan approval) or g2 (delivery approval).")] string gate,
        [Description("The exact plan JSON being approved.")] string planJson,
        [Description("Identity of the human approver.")] string approvedBy,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(runId, out var id))
        {
            throw new McpException($"'{runId}' is not a valid run id (GUID expected).");
        }

        if (!Enum.TryParse<ApprovalGate>(gate, ignoreCase: true, out var parsedGate))
        {
            throw new McpException($"Unknown gate '{gate}'. Expected: g1 or g2.");
        }

        try
        {
            var approbation = await _approvals.RecordApprovalAsync(id, parsedGate, planJson, approvedBy, cancellationToken);

            // L'approbation est l'evenement qui fait AVANCER le run (#47) : c'est meme le seul
            // moment ou un humain se prononce. G1 ouvre l'implementation, G2 ouvre la livraison.
            // L'etat suit donc ce qui vient de se passer, au lieu d'attendre une cloture qui
            // parcourait tout le chemin d'un coup, longtemps apres.
            if (_runs is not null)
            {
                await RunProgress.AdvanceAsync(
                    _runs, id,
                    parsedGate == ApprovalGate.G1 ? RunState.Implementation : RunState.AwaitingG2,
                    cancellationToken);
            }

            return approbation;
        }
        catch (Exception ex) when (ex is RunNotFoundException or InvalidOperationException or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "verify_approval")]
    [Description("Verifies in code that a plan hash matches a persisted approval of the run. Provide either the plan JSON (hashed server-side) or the plan hash.")]
    public async Task<ApprovalVerification> VerifyApprovalAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("The exact plan JSON to verify (mutually exclusive with planHash).")] string? planJson = null,
        [Description("SHA-256 hash of the plan to verify (mutually exclusive with planJson).")] string? planHash = null,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(runId, out var id))
        {
            throw new McpException($"'{runId}' is not a valid run id (GUID expected).");
        }

        if (string.IsNullOrWhiteSpace(planJson) == string.IsNullOrWhiteSpace(planHash))
        {
            throw new McpException("Provide exactly one of 'planJson' or 'planHash'.");
        }

        var hash = planHash ?? PlanHash.Compute(planJson!);
        return await _approvals.VerifyApprovalAsync(id, hash, cancellationToken);
    }
}
