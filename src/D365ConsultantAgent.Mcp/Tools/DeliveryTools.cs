using System.ComponentModel;
using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Jobs;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

/// <summary>
/// Les revues ouvertes par une livraison (#97).
/// </summary>
/// <param name="Review">
/// La pull request des customizations : export de solution et rapport de livraison.
/// </param>
/// <param name="Code">
/// La pull request du code du client, quand le run en a produit. C'est la seule qui porte ce que
/// l'environnement executera vraiment ; <c>null</c> pour un ticket de configuration pure.
/// </param>
/// <param name="CodeRepo">Le depot de code concerne, pour que le refus « aucun » soit lisible.</param>
/// <param name="CodeError">
/// La PR de revue du code a échoué alors que celle des customizations était déjà créée (#147).
/// <para><b>Pourquoi ce champ existe.</b> Le 25/08/2026 sur le ticket 205, la seconde PR a échoué
/// (TF401398) et <b>seul l'échec remontait</b> : la PR #36, pourtant créée et active, était invisible
/// de l'appelant. Les deux réactions naturelles étaient fausses — rejouer en supposant que rien
/// n'avait eu lieu, ou rapporter « aucune PR ouverte ». La session ne l'a découvert qu'en sortant du
/// produit, avec <c>az repos pr list</c>. Un échec partiel doit se lire dans le résultat, pas
/// s'obtenir ailleurs.</para>
/// </param>
public sealed record DeliveryPullRequests(
    WorkTrackerPullRequest Review, WorkTrackerPullRequest? Code, string? CodeRepo, string? CodeError = null);

/// <summary>
/// Restitution tools (F-301, behind the central I2 gate): delivery report, pull request on
/// the customizations repo, work item update — the WI ↔ PR ↔ runId cross-links of the
/// cadrage §5 étape 6. Azure DevOps REST via IWorkTracker (Ado section).
/// </summary>
[McpServerToolType]
public sealed class DeliveryTools
{
    private readonly IRunLifecycleService _runs;
    private readonly IDeliveryReportService _reports;
    private readonly IWorkTracker _workTracker;
    private readonly IGitSnapshotWriter _git;
    private readonly SnapshotOptions _snapshots;
    private readonly AdoOptions _ado;
    private readonly IActionLogStore _journal;
    private readonly IUsageRecorder _usage;

    public DeliveryTools(
        IRunLifecycleService runs,
        IDeliveryReportService reports,
        IWorkTracker workTracker,
        IGitSnapshotWriter git,
        SnapshotOptions snapshots,
        AdoOptions ado,
        IActionLogStore journal,
        IUsageRecorder usage)
    {
        _runs = runs;
        _reports = reports;
        _workTracker = workTracker;
        _git = git;
        _snapshots = snapshots;
        _ado = ado;
        _journal = journal;
        _usage = usage;
    }

    [McpServerTool(Name = "generate_delivery_report")]
    [Description("Builds the run's delivery report (actions journal, approvals, quality, artifacts) as Markdown: archived as artifact and committed under tickets/<WI>/ when a customizations repo is configured. Requires an approved plan (runId + planHash).")]
    public Task<DeliveryReport> GenerateDeliveryReportAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, "generate_delivery_report", async (run, ct) =>
        {
            var report = await _reports.GenerateAsync(run.Id, ct);
            return (report, new { report.ArtifactRef, report.RepoRelativePath, report.CommitId });
        }, cancellationToken);
    }

    [McpServerTool(Name = "create_pull_request")]
    [Description("Opens the review pull requests of the run. Two, when the run committed to the client's code repo: (1) the customizations repo branch fix/<WI>, carrying the solution export and the delivery report; (2) the code repo branch code/<WI>, carrying WHATEVER CODE THE RUN COMMITTED — plug-in C# or a JavaScript web resource alike — the deliverable the client actually executes, and the one a human must read. The second one is raised only when this run's journal shows a successful commit naming a code repo: 'codeRepo' comes back null otherwise, and null means 'no such entry in THIS run's journal', never 'no code repo applies'. Both are idempotent: an active pull request for the same branch is reused, never duplicated. If the second fails, the first is still created and reported, with the cause in 'codeError' — do NOT re-run assuming nothing happened. Requires an approved plan (runId + planHash) and the Ado section configured.")]
    public Task<DeliveryPullRequests> CreatePullRequestAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Pull request title. Defaults to 'FIX <WI> — livraison D365ConsultantAgent'.")] string? title = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, "create_pull_request", async (run, ct) =>
        {
            var branch = $"fix/{run.WorkItemId}";
            var hasWorkingCopy = !string.IsNullOrWhiteSpace(_snapshots.RepoPath);
            if (hasWorkingCopy)
            {
                // Poste consultant : la branche part du HEAD courant, qui porte les snapshots du
                // run, et le rapport est (re)généré pour que son commit atterrisse dessus.
                await _git.CheckoutBranchAsync(_snapshots.RepoPath!, branch, ct);
            }

            var report = await _reports.GenerateAsync(run.Id, ct);

            // Sans copie de travail — cas du serveur hébergé, dont le conteneur ne contient pas
            // `git` — le rapport part directement par l'API REST d'Azure DevOps : aucun binaire
            // externe, aucun état sur le disque. Les snapshots XML de la solution, eux, exigent
            // `pac` et restent donc l'apanage du poste consultant.
            var files = hasWorkingCopy
                ? null
                : new Dictionary<string, string>
                {
                    [$"tickets/{run.WorkItemId}/delivery-report.md"] = report.Markdown,
                };

            var pullRequest = await _workTracker.CreatePullRequestAsync(new WorkTrackerPullRequestSpec(
                _snapshots.RepoPath ?? string.Empty,
                branch,
                _ado.TargetBranch,
                title ?? $"FIX {run.WorkItemId} — livraison D365ConsultantAgent",
                $"{report.Markdown}\n\n---\nRun `{run.Id}` — rapport archivé : `{report.ArtifactRef}`",
                files), ct);

            // Et la revue du CODE (#97). La PR ci-dessus porte l'export de solution et le rapport ;
            // le C# du plugin, lui, vit sur `plugins/<WI>` du depot de code du client. Sans cette
            // seconde PR, le seul livrable que le client executera n'a aucune revue a franchir —
            // c'est ainsi qu'un fichier de 6 912 caracteres sur une ligne est passe (#96).
            var codeRepo = await CodeRepositoryAsync(run, ct);
            var codeBranch = TicketBranch.For(run);
            WorkTrackerPullRequest? codePullRequest = null;
            string? codeError = null;
            if (codeRepo is not null)
            {
                try
                {
                    codePullRequest = await _workTracker.CreatePullRequestAsync(new WorkTrackerPullRequestSpec(
                        // Ni copie de travail ni fichiers : cette branche est deja sur le distant,
                        // poussee par commit_files. La branche cible est celle du depot de code, pas
                        // celle des customizations — d'ou le null, resolu par le tracker.
                        string.Empty,
                        codeBranch,
                        string.Empty,
                        $"FIX {run.WorkItemId} — code (revue)",
                        $"{report.Markdown}\n\n---\nRun `{run.Id}` — rapport archivé : `{report.ArtifactRef}`",
                        Files: null,
                        Repo: codeRepo), ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // #147 — la PR de revue ci-dessus EST creee. La laisser disparaitre derriere
                    // l'exception de la seconde, c'est obliger l'appelant a sortir du produit pour
                    // savoir ce qui a reussi. On rend donc le succes partiel, avec la cause.
                    //
                    // Et on nomme la reference demandee : Azure DevOps repond « the source and/or
                    // the target branch no longer exists » sans jamais dire LAQUELLE il a cherchee.
                    // Nous seuls le savons, et c'est ce qui menait droit a la cause le 25/08 (#141).
                    codeError = $"The code review pull request was NOT opened: {ex.Message} "
                        + $"(requested branch '{codeBranch}' into the default branch of repo '{codeRepo}'). "
                        + $"The customizations pull request #{pullRequest.Id} WAS created and is unaffected — "
                        + "do not re-run this tool expecting nothing to have happened. If the branch name is "
                        + "the problem, check that the workstation runner and this server are the same version.";
                }
            }

            var result = new DeliveryPullRequests(pullRequest, codePullRequest, codeRepo, codeError);
            return (result, new
            {
                pullRequest.Id,
                pullRequest.WebUrl,
                branch,
                report.ArtifactRef,
                codeRepo,
                codeBranch,
                codePullRequestId = codePullRequest?.Id,
                codePullRequestUrl = codePullRequest?.WebUrl,
                codeError,
            });
        }, cancellationToken);
    }

    [McpServerTool(Name = "create_work_item")]
    [Description("Creates a work item in the client's Azure DevOps project, in the INITIAL state of its process, linked to the run's ticket. Use it for what a TMA produces along the way and would otherwise lose in the chat: a defect found while working on something else, an assumed remainder, a reconciliation debt. The new item is NEVER created in a ready state — a human decides whether it becomes work, and read_work_item keeps refusing the content of a ticket no human has validated. Requires an approved plan (runId + planHash).")]
    public Task<WorkTrackerCreatedWorkItem> CreateWorkItemAsync(
        [Description("Run id (GUID) returned by start_run — the ticket this one was born from.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Title: what has to be done, readable by whoever triages the backlog.")] string title,
        [Description("Description (HTML allowed): the observation, how it was established, and what it would take. Write it for someone who was not in this conversation.")] string description,
        [Description("Work item type as it exists in the project's process (Issue, Bug, Task...). Defaults to Issue.")] string? type = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, "create_work_item", async (run, ct) =>
        {
            var cree = await _workTracker.CreateWorkItemAsync(new WorkTrackerNewWorkItem(
                string.IsNullOrWhiteSpace(type) ? "Issue" : type!,
                title,
                description,
                run.WorkItemId), ct);

            return (cree, new { cree.Id, cree.Type, cree.State, cree.WebUrl, bornFrom = run.WorkItemId });
        }, cancellationToken);
    }

    [McpServerTool(Name = "update_work_item")]
    [Description("Updates the Azure DevOps work item of the run: delivery comment, optional state change (defaults to Ado:DeliveryState when configured), optional pull request link. THE COMMENT'S SHAPE IS FIXED BY THE SERVER — fill the named sections (built, behaviour, quality, notVerified) and it renders them; do not compose the text yourself, or every ticket reads differently and nobody opens the next one. The run, the FIX solution and the pull requests are written in for you. Azure DevOps renders HTML, not Markdown, so write plain sentences — the server does the markup. The comment and the PR link are always applied; if the target state is refused by the project's process, 'stateApplied' comes back false with the accepted states in 'stateError' — the delivery is recorded either way. Requires an approved plan (runId + planHash).")]
    public Task<WorkTrackerWorkItemUpdate> UpdateWorkItemAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan. Omit it to post a COMMENT ONLY — no state change, no PR link — which is how an analysis run or an escalated run leaves a trace on the ticket (#57).")] string? planHash = null,
        [Description("What was built, one entry per component or change. The server renders the list — write plain sentences, no bullets, no Markdown.")] string[]? built = null,
        [Description("What the change DOES for a user, in plain language. One short paragraph.")] string? behaviour = null,
        [Description("Dependency check and Solution Checker outcome, and what any finding means.")] string? quality = null,
        [Description("What this delivery does NOT establish — anything reviewed but never executed, or left to a manual pass. Say it here rather than let a reader assume it was tested.")] string? notVerified = null,
        [Description("Escape hatch: post this exact text instead of the standard sections. Prefer the sections — every ticket then reads the same way, which is what makes a delivery comment worth opening.")] string? comment = null,
        [Description("Target state (process-specific, e.g. 'À valider'). Defaults to Ado:DeliveryState; omit both to leave the state untouched.")] string? state = null,
        [Description("Pull request id to link (ArtifactLink WI ↔ PR).")] int? pullRequestId = null,
        [Description("New work item title. Use it ONLY when the delivery established that the current title is factually WRONG (a symptom the traces disproved, for instance): the title is what a human reads first when reopening the ticket, and leaving a false one there misinforms the client long after the fix. Azure DevOps keeps the previous title in its history. Requires an approved plan.")] string? title = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, "update_work_item", async (run, ct) =>
        {
            // Sans planHash, la gate a laissé passer un commentaire SEUL (#57). Le tool doit tenir
            // la même ligne : ni état, ni lien de PR — y compris l'état PAR DÉFAUT de l'instance,
            // qui modifierait le ticket sans qu'aucun plan n'ait été approuvé.
            var traceabilityOnly = string.IsNullOrWhiteSpace(planHash);

            // La PR du code est retrouvée dans le journal (#97) : depuis le ticket, on doit pouvoir
            // atteindre les DEUX revues — la solution livrée, et le code qui l'implémente.
            var codePullRequest = traceabilityOnly ? null : await CodePullRequestAsync(run, ct);

            var update = await _workTracker.UpdateWorkItemAsync(new WorkTrackerWorkItemSpec(
                run.WorkItemId,
                DeliveryComment.Compose(
                    run, pullRequestId, codePullRequest, comment, built, behaviour, quality, notVerified),
                traceabilityOnly ? null : state ?? _ado.DeliveryState,
                traceabilityOnly ? null : pullRequestId,
                codePullRequest is null ? null : [codePullRequest],
                // Reecrire la demande d'un client passe par la gate, comme toute ecriture : sans
                // plan approuve, on ne touche qu'au commentaire.
                traceabilityOnly ? null : title), ct);

            return (update, new
            {
                update.State,
                update.StateApplied,
                update.StateError,
                update.PullRequestLinked,
                update.PullRequestAlreadyLinked,
                pullRequestId,
                codePullRequestId = codePullRequest?.Id,
                titleRewritten = traceabilityOnly ? null : title,
            });
        }, cancellationToken);
    }

    /// <summary>
    /// Le depot de code touche par ce run, ou <c>null</c> quand il n'y en a pas — un ticket de
    /// configuration pure n'a pas de code a faire relire, et lui inventer une pull request vide
    /// serait pire que de n'en ouvrir aucune.
    /// </summary>
    /// <summary>
    /// Le dépôt de code touché par ce run, s'il y en a un.
    ///
    /// <para><b>On regarde ce qui a été COMMITÉ, pas quel tool a créé la branche (#133).</b> La
    /// version précédente ne consultait que <c>create_plugin_branch</c> : un ticket qui ne produit
    /// que du JavaScript passe par <c>scaffold_webresource</c> puis <c>commit_files</c> et n'appelle
    /// jamais ce tool. Sa branche partait donc sur le distant, avec ses commits, et <b>personne
    /// n'était invité à la relire</b> — alors que le script est précisément ce que le client
    /// exécute. Constaté le 22/08/2026 sur le ticket 209.</para>
    /// </summary>
    private async Task<string?> CodeRepositoryAsync(Run run, CancellationToken cancellationToken)
    {
        var journal = await _journal.GetByRunAsync(run.Id, cancellationToken);

        foreach (var entree in journal.Where(e =>
            e.Outcome == ActionOutcome.Success
            && (e.ToolName == "commit_files" || e.ToolName == "create_plugin_branch")).Reverse())
        {
            var depot = Lire(entree.PayloadJson, "Repo");
            if (!string.IsNullOrWhiteSpace(depot))
            {
                return depot;
            }
        }

        return null;
    }

    /// <summary>
    /// La pull request de code deja ouverte par <c>create_pull_request</c>, retrouvee dans le
    /// journal. La lire plutot que la demander evite qu'une livraison la perde parce que l'agent
    /// a oublie de la repasser en parametre.
    /// </summary>
    private async Task<WorkTrackerPullRequestLink?> CodePullRequestAsync(Run run, CancellationToken cancellationToken)
    {
        var journal = await _journal.GetByRunAsync(run.Id, cancellationToken);
        foreach (var entree in journal.Where(e =>
            e.ToolName == "create_pull_request" && e.Outcome == ActionOutcome.Success).Reverse())
        {
            var id = Lire(entree.PayloadJson, "codePullRequestId");
            if (int.TryParse(id, out var prId))
            {
                return new WorkTrackerPullRequestLink(prId, Lire(entree.PayloadJson, "codeRepo"));
            }
        }

        return null;
    }

    private static string? Lire(string? payloadJson, string propriete)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(payloadJson);
            return document.RootElement.TryGetProperty(propriete, out var valeur) && valeur.ValueKind is not JsonValueKind.Null
                ? valeur.ToString()
                : null;
        }
        catch (JsonException)
        {
            // Un payload illisible ne doit pas faire echouer une livraison : au pire, on ouvre une
            // pull request de plus, ce que l'idempotence du tracker absorbe.
            return null;
        }
    }

    private async Task<T> ExecuteAsync<T>(
        string runId, string toolName, Func<Run, CancellationToken, Task<(T Result, object Payload)>> operation, CancellationToken cancellationToken)
    {
        if (!Guid.TryParse(runId, out var id))
        {
            throw new McpException($"'{runId}' is not a valid run id (GUID expected).");
        }

        var run = await _runs.GetAsync(id, cancellationToken)
            ?? throw new McpException($"Run '{runId}' does not exist in the current tenant.");

        try
        {
            var (result, payload) = await operation(run, cancellationToken);
            await JournalAsync(run, toolName, ActionOutcome.Success, payload, cancellationToken);
            await _usage.RecordAsync(UsageKind.WriteToolCall, 1, "call", run.Id, run.WorkItemId, """{"outcome":"success"}""", cancellationToken);
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // La livraison enchaîne git + REST Azure DevOps : les échecs (PAT refusé, dépôt/branche
            // absents, push rejeté) remontaient en « An error occurred » opaque quand ce n'était pas
            // une InvalidOperationException. On déroule la chaîne pour rendre la cause actionnable.
            var detail = Flatten(ex);
            await JournalAsync(run, toolName, ActionOutcome.Error, new { error = detail }, cancellationToken);
            throw new McpException(detail);
        }
    }

    private static string Flatten(Exception ex)
    {
        var messages = new List<string>();
        for (Exception? current = ex; current is not null; current = current.InnerException)
        {
            var message = current.Message.Trim();
            if (message.Length > 0 && (messages.Count == 0 || messages[^1] != message))
            {
                messages.Add(message);
            }
        }

        return string.Join(" -> ", messages);
    }

    private Task JournalAsync(Run run, string toolName, ActionOutcome outcome, object payload, CancellationToken cancellationToken)
    {
        return _journal.AppendAsync(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = toolName,
            Outcome = outcome,
            PayloadJson = JsonSerializer.Serialize(payload),
        }, cancellationToken);
    }
}
