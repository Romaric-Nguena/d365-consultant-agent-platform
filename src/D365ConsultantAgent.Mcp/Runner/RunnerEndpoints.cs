using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Jobs;

namespace D365ConsultantAgent.Mcp.Runner;

/// <summary>
/// Ce que le runner consultant appelle à la place de la base de contrôle (ADR-016).
///
/// <para><b>Pourquoi ces endpoints existent.</b> Le 30/07/2026, le parcours d'installation en
/// conditions réelles a montré que le poste d'un consultant ne peut pas joindre PostgreSQL : le
/// serveur ne porte qu'une règle de pare-feu, <c>AllowAzureServices</c>. Ouvrir par IP a été
/// écarté — les adresses changent, et cela mettrait une base **multi-clients** à portée de
/// portables. Le runner garde donc ce qui exige la machine (compiler, tester, committer) et
/// demande la gouvernance au serveur.</para>
///
/// <para><b>Sélection et habilitation.</b> Le chemin <c>/runner/{esnId}/{envCode}/…</c> reprend
/// exactement le sélecteur du connecteur MCP : <c>TenantResolutionMiddleware</c> résout le schéma
/// et vérifie le rattachement identité→env (ADR-015). Aucune seconde façon d'autoriser n'est
/// introduite ici — c'est délibéré, une deuxième porte est une deuxième serrure à surveiller.</para>
///
/// <para><b>Ce que le serveur ne croit pas sur parole.</b> L'<see cref="ActionLogEntry.Actor"/>
/// envoyé par le runner est <b>effacé</b> : le journal l'estampille depuis l'identité du jeton.
/// Sans cela, un poste pourrait journaliser au nom de n'importe qui, et l'audit I5 ne vaudrait plus
/// rien.</para>
/// </summary>
public static class RunnerEndpoints
{
    private const string Base = "/runner/{esnId}/{envCode}";

    public static void MapRunnerEndpoints(this WebApplication app)
    {
        var runs = app.MapGroup(Base);

        runs.MapPost("/runs", async (StartRunRequest body, IRunLifecycleService lifecycle, CancellationToken ct) =>
        {
            var run = await lifecycle.StartRunAsync(body.WorkItemId, body.Type, body.Summary, ct);
            return Results.Ok(run);
        });

        runs.MapGet("/runs/{runId:guid}", async (Guid runId, IRunLifecycleService lifecycle, CancellationToken ct) =>
        {
            var run = await lifecycle.GetAsync(runId, ct);
            return run is null ? Results.NotFound(new { error = "run_not_found", runId }) : Results.Ok(run);
        });

        runs.MapPost("/runs/{runId:guid}/state", async (
            Guid runId, TransitionRequest body, IRunLifecycleService lifecycle, CancellationToken ct) =>
            Results.Ok(await lifecycle.TransitionAsync(runId, body.Target, ct)));

        runs.MapPost("/journal", async (ActionLogEntry entry, IActionLogStore journal, CancellationToken ct) =>
        {
            // I5 : l'acteur vient du jeton, jamais du corps de la requête. Le store estampille
            // depuis le contexte ambiant et ne remplace pas un acteur déjà présent — le laisser
            // passer reviendrait donc à laisser le poste choisir sa propre signature.
            entry.Actor = null;
            return Results.Ok(await journal.AppendAsync(entry, ct));
        });

        runs.MapGet("/journal/{runId:guid}", async (Guid runId, IActionLogStore journal, CancellationToken ct) =>
            Results.Ok(await journal.GetByRunAsync(runId, ct)));

        runs.MapPost("/usage", async (UsageRequest body, IUsageRecorder usage, CancellationToken ct) =>
        {
            await usage.RecordAsync(body.Kind, body.Quantity, body.Unit, body.RunId, body.WorkItemId, body.MetadataJson, ct);
            return Results.Accepted();
        });

        // La gate d'écriture (I2) doit tenir sur le poste **exactement comme sur le serveur**, et
        // c'est ici qu'elle est arbitrée : les approbations vivent dans le plan de contrôle, hors
        // de portée de la machine. Le runner demande, le serveur tranche — jamais l'inverse.
        //
        // Trou trouvé le 03/08/2026 en jouant T5 : le mode mince n'enregistrait pas
        // `IApprovalService`, donc TOUT tool d'écriture du poste était refusé (« approval service
        // unavailable »). Quatre interfaces avaient été remotées, il en fallait cinq — et seul un
        // vrai ticket plugin pouvait le révéler.
        runs.MapPost("/approvals/verify", async (
            VerifyWriteRequest body, IApprovalService approvals, CancellationToken ct) =>
        {
            try
            {
                await approvals.EnsureWriteAllowedAsync(body.RunId, body.PlanHash, body.ToolName, ct);
                return Results.Ok(new { allowed = true, reason = (string?)null });
            }
            catch (ApprovalRequiredException ex)
            {
                // 200 avec `allowed: false` plutôt qu'un 4xx : le refus est une RÉPONSE métier que
                // le poste doit relayer mot pour mot, pas une erreur de transport à interpréter.
                return Results.Ok(new { allowed = false, reason = ex.Message });
            }
        });

        // Les artefacts du poste passent par ici, et pas par le stockage directement.
        //
        // Donner à chaque consultant un accès données au compte de stockage contredirait la
        // promesse d'ADR-016 — « une URL et un jeton » — et ouvrirait un second chemin à
        // surveiller. Le serveur a déjà cet accès : il écrit pour le poste, sous le même contrôle
        // d'habilitation que tout le reste. Trouvé en jouant T5 le 03/08/2026, quand l'assembly
        // compilée sur la machine n'avait aucun moyen d'atteindre le serveur qui doit l'enregistrer.
        runs.MapPost("/artifacts/{workItemId}/{runId:guid}/{**name}", async (
            string workItemId, Guid runId, string name,
            HttpRequest request, IArtifactStore artifacts, CancellationToken ct) =>
        {
            var reference = await artifacts.SaveAsync(
                new ArtifactLocation(workItemId, runId, name),
                request.Body,
                request.ContentType ?? "application/octet-stream",
                ct);

            return Results.Ok(new { reference });
        }).DisableAntiforgery();

        runs.MapGet("/artifacts/{**reference}", async (
            string reference, IArtifactStore artifacts, CancellationToken ct) =>
        {
            if (!await artifacts.ExistsAsync(reference, ct))
            {
                return Results.NotFound(new { error = "artifact_not_found", reference });
            }

            return Results.Stream(await artifacts.OpenReadAsync(reference, ct), "application/octet-stream");
        });

        // Le poste reçoit l'URL de clonage **déjà construite** : il n'a ni organisation, ni projet,
        // ni secret (ADR-016). Ce n'est pas un contournement du cloisonnement — une URL de dépôt
        // n'est pas un secret, et git s'authentifie avec les identifiants du consultant, qui a déjà
        // accès au dépôt de son client. Le commit porte alors SON identité, là où un PAT de service
        // l'aurait effacée.
        runs.MapGet("/source-repos", (
            ISourceRepoProvider sources,
            AdoOptions instance,
            ICurrentTenantConnectionSource? connexions,
            ISecretResolver secrets) =>
        {
            // ⚠️ La connexion Azure DevOps doit être celle DU CLIENT, pas celle de l'instance.
            //
            // Première version : `AdoOptions` injecté directement, donc l'organisation et le projet
            // de l'hôte. Sur cet environnement, cela désignait le projet d'un AUTRE espace, et le
            // dépôt n'existait pas (`TF401019`). Dans un produit multi-clients ce n'est pas une URL
            // fausse, c'est **la connexion d'un client qui en désigne un autre** — le poste aurait
            // cloné le dépôt d'autrui en croyant travailler pour le sien. Constaté en jouant T5 le
            // 03/08/2026, avec le repli d'instance qui masquait l'erreur au lieu de la révéler.
            var ado = TenantAdoResolver.Resolve(connexions?.GetConnectionsJson(), instance, secrets);
            return Results.Ok(sources.GetSourceRepos().Select(r => r with { CloneUrl = CloneUrl(ado, r) }));
        });

        // Le depot de LIVRAISON, ou atterrissent les snapshots de solution et le rapport. Distinct
        // des sources : on y ecrit, on n'y lit pas. Le poste ne peut pas le composer lui-meme — il
        // n'a ni organisation, ni projet (ADR-016) — et il ne doit surtout pas retomber sur ceux de
        // l'instance : ce serait la connexion d'un client en designant un autre (meme piege que
        // ci-dessus, TF401019).
        runs.MapGet("/delivery-repo", (
            IDeliveryRepoProvider delivery,
            AdoOptions instance,
            ICurrentTenantConnectionSource? connexions,
            ISecretResolver secrets) =>
        {
            var repo = delivery.GetDeliveryRepo();
            if (repo is null)
            {
                return Results.NotFound();
            }

            var ado = TenantAdoResolver.Resolve(connexions?.GetConnectionsJson(), instance, secrets);
            var url = string.IsNullOrWhiteSpace(ado.OrgUrl) || string.IsNullOrWhiteSpace(ado.Project)
                ? null
                : $"{ado.OrgUrl!.TrimEnd('/')}/{ado.Project}/_git/{repo.Repo}";
            return Results.Ok(repo with { CloneUrl = url });
        });
    }

    private static string? CloneUrl(AdoOptions ado, SourceRepo repo) =>
        string.IsNullOrWhiteSpace(ado.OrgUrl) || string.IsNullOrWhiteSpace(ado.Project)
            ? null
            : $"{ado.OrgUrl!.TrimEnd('/')}/{ado.Project}/_git/{repo.Repo}";
}

/// <summary>Ouverture d'un run depuis le poste.</summary>
public sealed record StartRunRequest(string WorkItemId, RunType Type = RunType.Bug, string? Summary = null);

/// <summary>Demande de vérification de la gate d'écriture, faite par le poste.</summary>
public sealed record VerifyWriteRequest(Guid RunId, string PlanHash, string ToolName);

/// <summary>Transition d'état d'un run.</summary>
public sealed record TransitionRequest(RunState Target);

/// <summary>
/// Consommation à enregistrer. Reprend la signature de <see cref="IUsageRecorder.RecordAsync"/> :
/// un corps qui s'en écarterait obligerait à traduire, et une traduction se désynchronise.
/// </summary>
public sealed record UsageRequest(
    UsageKind Kind,
    decimal Quantity,
    string Unit,
    Guid? RunId = null,
    string? WorkItemId = null,
    string? MetadataJson = null);
