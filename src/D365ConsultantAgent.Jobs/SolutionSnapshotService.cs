using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Jobs;

public sealed class SolutionSnapshotService : ISolutionSnapshotService
{
    private static readonly string[] AllowedLabels = ["before", "after"];

    private readonly IRunLifecycleService _runs;
    private readonly IRunRepository? _runRepository;
    private readonly IDataverseGateway? _dataverse;
    private readonly IArtifactStore _artifacts;
    private readonly IActionLogStore _journal;
    private readonly IUsageRecorder _usage;
    private readonly ISolutionUnpacker _unpacker;
    private readonly IGitSnapshotWriter _git;
    private readonly ISnapshotWorkspace _workspace;
    private readonly TimeProvider _time;

    public SolutionSnapshotService(
        IRunLifecycleService runs,
        IRunRepository? runRepository,
        IDataverseGateway? dataverse,
        IArtifactStore artifacts,
        IActionLogStore journal,
        IUsageRecorder usage,
        ISolutionUnpacker unpacker,
        IGitSnapshotWriter git,
        ISnapshotWorkspace workspace,
        TimeProvider time)
    {
        _runs = runs;
        _runRepository = runRepository;
        _dataverse = dataverse;
        _artifacts = artifacts;
        _journal = journal;
        _usage = usage;
        _unpacker = unpacker;
        _git = git;
        _workspace = workspace;
        _time = time;
    }

    public bool Enabled => _workspace.Enabled;

    public async Task<SolutionExportResult> ExportAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        var (run, fix) = await ResolveAsync(runId, cancellationToken);

        var artifactRef = await ExportToArtifactAsync(run, fix, "export", cancellationToken);

        await JournalAsync(run, "export_solution", new { fix, artifactRef }, cancellationToken);
        return new SolutionExportResult(fix, artifactRef);
    }

    public async Task<SolutionCaptureResult> CaptureAsync(
        Guid runId, string solutionUniqueName, CancellationToken cancellationToken = default)
    {
        var nom = solutionUniqueName?.Trim() ?? string.Empty;
        if (nom.Length == 0)
        {
            throw new ArgumentException(
                "Empty solution name. Give the UNIQUE name of the solution to capture — the one "
                + "without spaces or accents, shown in the 'Name' column of the solution list — not "
                + "its display name.");
        }

        // Pas de ResolveAsync ici, et c'est deliberate : capturer ne demande pas de FIX. Le besoin
        // — figer un environnement AVANT d'intervenir — se presente justement quand rien n'a encore
        // ete construit.
        var run = await _runs.GetAsync(runId, cancellationToken) ?? throw new RunNotFoundException(runId);

        if (_dataverse is null)
        {
            throw new InvalidOperationException(
                "This host has no Dataverse connection: capture the solution through the hosted connector.");
        }

        byte[] zip;
        try
        {
            zip = await _dataverse.ExportSolutionAsync(nom, cancellationToken);
        }
        catch (Exception ex) when (ex is DataverseGatewayException or InvalidOperationException)
        {
            await JournalAsync(run, "capture_solution", new { solution = nom, refus = ex.Message }, cancellationToken);
            throw new InvalidOperationException(
                $"Solution '{nom}' could not be exported from this environment: {ex.Message} "
                + "Check that this really is its UNIQUE name (no spaces, no accents) and not its "
                + "display name — that is the most frequent confusion.", ex);
        }

        await using var contenu = new MemoryStream(zip);
        var artifactRef = await _artifacts.SaveAsync(
            new ArtifactLocation(run.WorkItemId, run.Id,
                $"captures/{nom}-{_time.GetUtcNow().UtcDateTime:yyyyMMddHHmmss}.zip"),
            contenu, "application/zip", cancellationToken);

        await JournalAsync(
            run, "capture_solution",
            new { solution = nom, artifactRef, sizeBytes = zip.LongLength }, cancellationToken);

        return new SolutionCaptureResult(nom, artifactRef, zip.LongLength);
    }

    public async Task<SolutionSnapshotResult> SnapshotAsync(
        Guid runId, string label, string? artifactRef = null, CancellationToken cancellationToken = default)
    {
        label = label.ToLowerInvariant();
        if (!AllowedLabels.Contains(label))
        {
            throw new ArgumentException($"Unknown snapshot label '{label}'. Expected: before or after.");
        }

        if (!Enabled)
        {
            throw new InvalidOperationException(
                "No customisations repository is declared for this client: set it in the console "
                + "(client record → Azure DevOps → delivery repository). Reminder: unpacking runs on the "
                + "consultant's workstation — the hosted server has neither git nor pac (get_server_info "
                + "says so).");
        }

        var (run, fix) = await ResolveAsync(runId, cancellationToken);
        var result = await SnapshotCoreAsync(run, fix, label, artifactRef, cancellationToken);

        await JournalAsync(run, "unpack_to_git", result, cancellationToken);
        return result;
    }

    public async Task<SolutionSnapshotResult?> EnsureBeforeSnapshotAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        // `_runRepository` est nul sur un poste consultant : la base de controle lui est fermee
        // (#61), et prendre l'empreinte AVANT modification n'est pas son role — c'est le premier
        // tool d'ecriture du serveur qui la declenche. Marquer le run est ce qui rend ce snapshot
        // unique ; sans ce marquage, on le reprendrait a chaque appel et « avant » designerait un
        // etat de plus en plus tardif. Mieux vaut ne rien faire que produire un avant qui ment.
        if (!Enabled || _runRepository is null)
        {
            return null;
        }

        var run = await _runs.GetAsync(runId, cancellationToken);
        if (run is null || run.BeforeSnapshotAtUtc is not null || string.IsNullOrWhiteSpace(run.FixSolutionUniqueName))
        {
            return null;
        }

        var result = await SnapshotCoreAsync(run, run.FixSolutionUniqueName, "before", null, cancellationToken);

        run.BeforeSnapshotAtUtc = _time.GetUtcNow().UtcDateTime;
        await _runRepository!.UpdateAsync(run, cancellationToken);

        await JournalAsync(run, "unpack_to_git", result, cancellationToken);
        return result;
    }

    private async Task<SolutionSnapshotResult> SnapshotCoreAsync(
        Run run, string fix, string label, string? exported, CancellationToken cancellationToken)
    {
        // Passage de relais entre les deux hôtes (ADR-016) : le serveur sait exporter — il a la
        // connexion Dataverse — et le poste sait dépaqueter — il a `pac` et un disque. Quand
        // l'export est déjà fait, on le reprend au lieu de le refaire ; c'est le même mécanisme que
        // pour l'assembly compilée, et l'artefact reste la source de vérité de ce qui est dépaqueté.
        var artifactRef = exported ?? await ExportToArtifactAsync(run, fix, label, cancellationToken);

        // Re-read the archived zip: the artifact store is the source of truth for what was unpacked.
        byte[] zip;
        await using (var stream = await _artifacts.OpenReadAsync(artifactRef, cancellationToken))
        using (var buffer = new MemoryStream())
        {
            await stream.CopyToAsync(buffer, cancellationToken);
            zip = buffer.ToArray();
        }

        var zipPath = Path.Combine(Path.GetTempPath(), $"d365agent-{Guid.NewGuid():N}.zip");
        var safeWorkItem = new string(run.WorkItemId.Where(char.IsLetterOrDigit).ToArray());
        var relativePath = Path.Combine("tickets", safeWorkItem, label);
        var repoPath = await _workspace.GetWorkingCopyAsync(cancellationToken);
        var targetDirectory = Path.Combine(repoPath, relativePath);

        // Le snapshot appartient à la branche de livraison du ticket, celle que la pull request
        // ouvrira (`fix/<WI>`, F-301). Sans cela il restait sur la branche par défaut de la copie :
        // la PR ne le voyait pas, et la livraison se réduisait au rapport. Reprise et non
        // recréation — le snapshot « avant » y est peut-être déjà, et un rejeu ne doit pas l'effacer.
        var branch = $"fix/{safeWorkItem}";
        await _git.CheckoutTicketBranchAsync(repoPath, branch, cancellationToken);

        try
        {
            await File.WriteAllBytesAsync(zipPath, zip, cancellationToken);
            if (Directory.Exists(targetDirectory))
            {
                Directory.Delete(targetDirectory, recursive: true);
            }

            Directory.CreateDirectory(targetDirectory);
            await _unpacker.UnpackAsync(zipPath, targetDirectory, cancellationToken);
        }
        finally
        {
            File.Delete(zipPath);
        }

        var commit = await _git.CommitAsync(
            repoPath,
            relativePath.Replace('\\', '/'),
            $"FIX snapshot {label}: {fix} (run {run.Id:D})",
            cancellationToken);

        // La poussée est ce qui rend le travail visible au client. Non bloquante : un commit local
        // reste rattrapable, alors qu'échouer ici perdrait le dépaquetage déjà fait — et la trace
        // du refus part au journal, pour que « livré » ne puisse pas se dire d'un travail resté sur
        // le poste.
        var pushRefus = await _git.TryPushAsync(repoPath, branch, cancellationToken);
        if (pushRefus is not null)
        {
            await JournalAsync(run, "unpack_to_git", new { branch, pushRefused = pushRefus }, cancellationToken);
        }

        return new SolutionSnapshotResult(
            fix, label, artifactRef, relativePath.Replace('\\', '/'), commit.CommitId, commit.Changed);
    }

    private async Task<string> ExportToArtifactAsync(Run run, string fix, string label, CancellationToken cancellationToken)
    {
        if (_dataverse is null)
        {
            throw new InvalidOperationException(
                "This host has no Dataverse connection: export the solution through the hosted "
                + "connector (export_solution), then call unpack_to_git again with the artifact "
                + "reference you got.");
        }

        var zip = await _dataverse.ExportSolutionAsync(fix, cancellationToken);

        await using var content = new MemoryStream(zip);
        return await _artifacts.SaveAsync(
            new ArtifactLocation(run.WorkItemId, run.Id, $"exports/{label}-{_time.GetUtcNow().UtcDateTime:yyyyMMddHHmmss}.zip"),
            content,
            "application/zip",
            cancellationToken);
    }

    private async Task<(Run Run, string Fix)> ResolveAsync(Guid runId, CancellationToken cancellationToken)
    {
        var run = await _runs.GetAsync(runId, cancellationToken)
            ?? throw new RunNotFoundException(runId);
        if (string.IsNullOrWhiteSpace(run.FixSolutionUniqueName))
        {
            throw new InvalidOperationException($"Run '{runId}' has no FIX solution yet: call create_fix_solution first.");
        }

        return (run, run.FixSolutionUniqueName);
    }

    private async Task JournalAsync(Run run, string toolName, object payload, CancellationToken cancellationToken)
    {
        await _journal.AppendAsync(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = toolName,
            Outcome = ActionOutcome.Success,
            PayloadJson = JsonSerializer.Serialize(payload),
        }, cancellationToken);

        await _usage.RecordAsync(
            UsageKind.WriteToolCall, 1, "call", run.Id, run.WorkItemId,
            $$"""{"tool":"{{toolName}}","outcome":"success"}""",
            cancellationToken);
    }
}
