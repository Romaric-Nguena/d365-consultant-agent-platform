using System.Text;
using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Jobs;

/// <summary>
/// Builds the Markdown delivery report of a run (F-301) from the authoritative sources —
/// the append-only action journal (I5), approvals, quality gates — archives it as an
/// artifact and commits it under tickets/&lt;WI&gt;/ in the customizations repo when one is
/// configured. The report carries the cross-references WI ↔ runId ↔ FIX ↔ artifacts.
/// </summary>
public sealed class DeliveryReportService : IDeliveryReportService
{
    private readonly IRunLifecycleService _runs;
    private readonly IActionLogStore _journal;
    private readonly IArtifactStore _artifacts;
    private readonly IGitSnapshotWriter _git;
    private readonly ISnapshotWorkspace _workspace;
    private readonly TimeProvider _clock;

    public DeliveryReportService(
        IRunLifecycleService runs,
        IActionLogStore journal,
        IArtifactStore artifacts,
        IGitSnapshotWriter git,
        ISnapshotWorkspace workspace,
        TimeProvider clock)
    {
        _runs = runs;
        _journal = journal;
        _artifacts = artifacts;
        _git = git;
        _workspace = workspace;
        _clock = clock;
    }

    public async Task<DeliveryReport> GenerateAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        var run = await _runs.GetAsync(runId, cancellationToken) ?? throw new RunNotFoundException(runId);
        var entries = await _journal.GetByRunAsync(runId, cancellationToken);

        var markdown = await BuildAsync(run, entries, cancellationToken);

        using var stream = new MemoryStream(Encoding.UTF8.GetBytes(markdown));
        var artifactRef = await _artifacts.SaveAsync(
            new ArtifactLocation(run.WorkItemId, run.Id, "delivery-report.md"), stream, "text/markdown", cancellationToken);

        string? repoRelativePath = null;
        string? commitId = null;
        if (_workspace.Enabled)
        {
            var repoPath = await _workspace.GetWorkingCopyAsync(cancellationToken);
            repoRelativePath = Path.Combine("tickets", run.WorkItemId, "delivery-report.md").Replace('\\', '/');
            var fullPath = Path.Combine(repoPath, "tickets", run.WorkItemId, "delivery-report.md");
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            await File.WriteAllTextAsync(fullPath, markdown, cancellationToken);
            var commit = await _git.CommitAsync(
                repoPath, repoRelativePath,
                $"D365ConsultantAgent: delivery report {run.WorkItemId} (run {run.Id})", cancellationToken);
            commitId = commit.CommitId;
        }

        return new DeliveryReport(run.WorkItemId, markdown, artifactRef, repoRelativePath, commitId);
    }

    /// <summary>
    /// Le plan approuve, lu depuis son artefact et remis en forme (#16). <c>null</c> des que
    /// quelque chose manque — un rapport de livraison ne doit jamais echouer parce qu'un plan est
    /// illisible : c'est un confort de lecture, pas une preuve. La preuve, c'est le hash.
    /// </summary>
    private async Task<string?> LirePlanAsync(string? payloadJson, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            using var payload = JsonDocument.Parse(payloadJson);
            if (!payload.RootElement.TryGetProperty("planArtifactRef", out var reference)
                || reference.GetString() is not { Length: > 0 } artifactRef)
            {
                return null;
            }

            await using var flux = await _artifacts.OpenReadAsync(artifactRef, cancellationToken);
            using var lecteur = new StreamReader(flux);
            var contenu = await lecteur.ReadToEndAsync(cancellationToken);

            // Remis en forme quand c'est du JSON : un plan sur une seule ligne serait aussi
            // illisible que le blob qu'on remplace (meme lecon que #96).
            using var plan = JsonDocument.Parse(contenu);
            return JsonSerializer.Serialize(plan, new JsonSerializerOptions { WriteIndented = true });
        }
        catch (Exception ex) when (ex is JsonException or IOException or InvalidOperationException
            or KeyNotFoundException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private async Task<string> BuildAsync(
        Run run, IReadOnlyList<ActionLogEntry> entries, CancellationToken cancellationToken)
    {
        var report = new StringBuilder();
        report.AppendLine($"# Delivery report — {run.WorkItemId}");
        report.AppendLine();
        report.AppendLine($"| Run | FIX | Type | State | Generated (UTC) |");
        report.AppendLine($"|---|---|---|---|---|");
        report.AppendLine($"| `{run.Id}` | {run.FixSolutionUniqueName ?? "—"} | {run.Type} | {run.State} | {_clock.GetUtcNow():yyyy-MM-dd HH:mm} |");

        report.AppendLine();
        report.AppendLine("## Approvals (gates)");
        var approvals = entries.Where(e => e.ToolName == "record_approval").ToList();
        if (approvals.Count == 0)
        {
            report.AppendLine("No approval recorded.");
        }

        foreach (var approval in approvals)
        {
            report.AppendLine($"- {approval.OccurredAtUtc:yyyy-MM-dd HH:mm} UTC — {Compact(approval.PayloadJson)}");

            // #16 — le plan APPROUVE, en clair.
            //
            // La ligne ci-dessus ne portait qu'un hash et une reference d'artefact tronques : le
            // raisonnement etait archive, et illisible pour qui ouvre le rapport. Or c'est le plan
            // qui dit POURQUOI on a fait ce qu'on a fait — sur le ticket 201, c'est lui qui porte
            // le diagnostic tire des traces et le verdict « symptome infirme ».
            //
            // On le rend donc ici, a sa place : rattache a l'approbation humaine qui l'a valide, et
            // inseparable d'elle puisque le hash lie les deux.
            var plan = await LirePlanAsync(approval.PayloadJson, cancellationToken);
            if (plan is not null)
            {
                report.AppendLine();
                report.AppendLine("<details><summary>Approved plan</summary>");
                report.AppendLine();
                report.AppendLine("```json");
                report.AppendLine(plan);
                report.AppendLine("```");
                report.AppendLine();
                report.AppendLine("</details>");
            }
        }

        report.AppendLine();
        report.AppendLine("## Quality");
        var checker = entries.LastOrDefault(e => e.ToolName is "run_solution_checker" or "solution_checker");
        report.AppendLine(checker is null
            ? "Solution Checker: not run for this ticket."
            : $"Solution Checker ({checker.Outcome}, {checker.OccurredAtUtc:yyyy-MM-dd HH:mm} UTC) : {Compact(checker.PayloadJson)}");

        report.AppendLine();
        report.AppendLine("## Action journal (ff_actionlog, I5)");
        report.AppendLine("| UTC | Tool | Outcome | Detail |");
        report.AppendLine("|---|---|---|---|");
        foreach (var entry in entries)
        {
            report.AppendLine(
                $"| {entry.OccurredAtUtc:MM-dd HH:mm:ss} | {entry.ToolName} | {entry.Outcome} | {Compact(entry.PayloadJson)} |");
        }

        var artifactRefs = entries.Where(e => e.ArtifactRef is not null).Select(e => e.ArtifactRef!).Distinct().ToList();
        report.AppendLine();
        report.AppendLine("## Referenced artifacts");
        if (artifactRefs.Count == 0)
        {
            report.AppendLine("No offloaded artifact.");
        }

        foreach (var reference in artifactRefs)
        {
            report.AppendLine($"- `{reference}`");
        }

        return report.ToString();
    }

    /// <summary>One-line, pipe-safe payload excerpt for the report tables.</summary>
    private static string Compact(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return "—";
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            var flat = document.RootElement.ToString().Replace("\n", " ").Replace("|", "\\|");
            return flat.Length <= 160 ? flat : flat[..160] + "…";
        }
        catch (JsonException)
        {
            return payloadJson.Length <= 160 ? payloadJson : payloadJson[..160] + "…";
        }
    }
}
