using System.Text;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace D365ConsultantAgent.ControlPlane.Services;

public sealed class ApprovalService : IApprovalService
{
    private readonly ControlPlaneDbContext _db;
    private readonly IArtifactStore _artifacts;
    private readonly IActionLogStore _journal;
    private readonly TimeProvider _time;

    public ApprovalService(
        ControlPlaneDbContext db,
        IArtifactStore artifacts,
        IActionLogStore journal,
        TimeProvider time)
    {
        _db = db;
        _artifacts = artifacts;
        _journal = journal;
        _time = time;
    }

    public async Task<ApprovalRecord> RecordApprovalAsync(
        Guid runId,
        ApprovalGate gate,
        string planJson,
        string approvedBy,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(planJson);
        ArgumentException.ThrowIfNullOrWhiteSpace(approvedBy);

        var run = await _db.Runs.FirstOrDefaultAsync(r => r.Id == runId, cancellationToken)
            ?? throw new RunNotFoundException(runId);
        if (RunStateMachine.IsTerminal(run.State))
        {
            throw new InvalidOperationException($"Run '{runId}' is {run.State}: a terminal run cannot receive approvals.");
        }

        var planHash = PlanHash.Compute(planJson);
        var now = _time.GetUtcNow().UtcDateTime;

        // Plan stored as artifact first: the approval row must never reference a missing plan.
        await using var content = new MemoryStream(Encoding.UTF8.GetBytes(planJson));
        var artifactRef = await _artifacts.SaveAsync(
            new ArtifactLocation(run.WorkItemId, runId, $"plans/{gate.ToString().ToLowerInvariant()}-{planHash[..12]}.json"),
            content,
            "application/json",
            cancellationToken);

        var approval = new Approval
        {
            RunId = runId,
            Gate = gate,
            PlanHash = planHash,
            PlanArtifactRef = artifactRef,
            ApprovedBy = approvedBy,
            ApprovedAtUtc = now,
        };
        _db.Approvals.Add(approval);
        await _db.SaveChangesAsync(cancellationToken);

        await _journal.AppendAsync(new ActionLogEntry
        {
            RunId = runId,
            WorkItemId = run.WorkItemId,
            ToolName = "record_approval",
            Outcome = ActionOutcome.Success,
            Actor = approvedBy,
            PayloadJson =
                $$"""{"gate":"{{gate}}","planHash":"{{planHash}}","planArtifactRef":"{{artifactRef}}"}""",
        }, cancellationToken);

        return new ApprovalRecord(approval.Id, runId, gate, planHash, artifactRef, approvedBy, now);
    }

    public async Task<ApprovalVerification> VerifyApprovalAsync(
        Guid runId,
        string planHash,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(planHash);

        var match = await _db.Approvals
            .Where(a => a.RunId == runId && a.PlanHash == planHash)
            .OrderByDescending(a => a.ApprovedAtUtc)
            .FirstOrDefaultAsync(cancellationToken);
        if (match is not null)
        {
            return new ApprovalVerification(true, null, match.Gate, match.ApprovedBy, match.ApprovedAtUtc);
        }

        var anyForRun = await _db.Approvals.AnyAsync(a => a.RunId == runId, cancellationToken);
        return new ApprovalVerification(
            false,
            anyForRun
                ? "the plan hash differs from every approved plan of this run (the plan was modified after approval)"
                : "no approval has been recorded for this run");
    }

    public async Task EnsureWriteAllowedAsync(
        Guid runId,
        string planHash,
        string toolName,
        CancellationToken cancellationToken = default)
    {
        var run = await _db.Runs.FirstOrDefaultAsync(r => r.Id == runId, cancellationToken);

        string? reason = null;
        if (run is null)
        {
            reason = "the run does not exist in the current tenant";
        }
        else if (RunStateMachine.IsTerminal(run.State))
        {
            reason = $"the run is {run.State} and can no longer write";
        }
        else
        {
            var verification = await VerifyApprovalAsync(runId, planHash, cancellationToken);
            if (!verification.Approved)
            {
                reason = verification.Reason;
            }
        }

        if (reason is null)
        {
            return;
        }

        // Refused writes are journaled (invariant I5 — security signal for alerting, cadrage §10.2).
        await _journal.AppendAsync(new ActionLogEntry
        {
            RunId = runId,
            WorkItemId = run?.WorkItemId ?? "unknown",
            ToolName = toolName,
            Outcome = ActionOutcome.Refused,
            PayloadJson = $$"""{"reason":{{System.Text.Json.JsonSerializer.Serialize(reason)}},"planHash":"{{planHash}}"}""",
        }, cancellationToken);

        throw new ApprovalRequiredException(runId, toolName, reason);
    }
}
