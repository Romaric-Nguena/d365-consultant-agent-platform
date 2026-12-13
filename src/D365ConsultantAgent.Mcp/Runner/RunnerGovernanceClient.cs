using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Mcp.Runner;

/// <summary>
/// Configuration du mode « runner mince » (ADR-016). Deux valeurs, pas plus : le consultant reçoit
/// <b>une URL et un jeton</b>, de la même forme que son connecteur MCP — au lieu d'une chaîne de
/// connexion PostgreSQL et de l'URI d'un coffre. C'est ce qui permet de fermer la base de contrôle.
/// </summary>
public sealed class RunnerGovernanceOptions
{
    /// <summary>Base des endpoints, p. ex. <c>https://…/runner/1234/dev</c>. Vide = mode direct.</summary>
    public string? GovernanceUrl { get; init; }

    /// <summary>
    /// Jeton figé. Réservé aux tests et au dépannage : <b>un jeton expire</b>, et demander à un
    /// consultant d'en recoller un dans un fichier serait lui promettre une panne à date inconnue.
    /// En usage normal, laissez vide et laissez <see cref="Scope"/> faire le travail.
    /// </summary>
    public string? Token { get; init; }

    /// <summary>
    /// Portée demandée à Entra, p. ex. <c>api://&lt;clientId&gt;/.default</c>. Le jeton est obtenu
    /// par <c>DefaultAzureCredential</c> : la session <c>az login</c> du consultant, Visual Studio,
    /// ou des variables d'environnement — aucune manipulation de secret, et le renouvellement est
    /// assuré par la bibliothèque.
    /// </summary>
    public string? Scope { get; init; }

    public bool Enabled => !string.IsNullOrWhiteSpace(GovernanceUrl);

    public static RunnerGovernanceOptions FromConfiguration(IConfiguration configuration) => new()
    {
        GovernanceUrl = configuration["D365ConsultantAgent:Runner:GovernanceUrl"],
        Token = configuration["D365ConsultantAgent:Runner:Token"],
        Scope = configuration["D365ConsultantAgent:Runner:Scope"],
    };
}

/// <summary>
/// D'où vient le jeton du runner. Un jeton figé l'emporte quand il est fourni (tests, dépannage) ;
/// sinon la portée est demandée à <c>DefaultAzureCredential</c>, qui trouve l'identité là où le
/// consultant l'a déjà — <c>az login</c> en tête.
///
/// <para>Ni l'un ni l'autre n'est configuré : on n'envoie <b>aucun</b> en-tête d'autorisation. Le
/// serveur répondra 401, ce qui est le bon message ; fabriquer un en-tête vide donnerait un refus
/// plus obscur.</para>
/// </summary>
public sealed class RunnerTokenProvider
{
    private readonly RunnerGovernanceOptions _options;
    private readonly Azure.Core.TokenCredential? _credential;

    public RunnerTokenProvider(RunnerGovernanceOptions options)
    {
        _options = options;
        _credential = string.IsNullOrWhiteSpace(options.Scope) ? null : new Azure.Identity.DefaultAzureCredential();
    }

    public async Task<string?> GetAsync(CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(_options.Token))
        {
            return _options.Token;
        }

        if (_credential is null)
        {
            return null;
        }

        var token = await _credential.GetTokenAsync(
            new Azure.Core.TokenRequestContext([_options.Scope!]), cancellationToken);
        return token.Token;
    }
}

/// <summary>
/// Client HTTP partagé par les quatre implémentations ci-dessous. Il ne fait rien de plus que
/// parler au serveur : la gouvernance, elle, reste entièrement de l'autre côté.
///
/// <para>Un échec est <b>relayé avec le corps de la réponse</b>. Le serveur explique pourquoi il
/// refuse — habilitation, run inconnu, état illégal — et perdre ce texte en route rendrait le
/// diagnostic impossible depuis le poste, ce qui est précisément le défaut corrigé en #60.</para>
/// </summary>
public sealed class RunnerGovernanceClient
{
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly HttpClient _http;
    private readonly RunnerTokenProvider _tokens;

    public RunnerGovernanceClient(HttpClient http, RunnerGovernanceOptions options, RunnerTokenProvider tokens)
    {
        _http = http;
        _tokens = tokens;
        _http.BaseAddress = new Uri(options.GovernanceUrl!.TrimEnd('/') + "/");
    }

    public async Task<T?> GetAsync<T>(string path, bool nullOn404, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        using var response = await SendAsync(request, ct);
        if (nullOn404 && response.StatusCode == HttpStatusCode.NotFound)
        {
            return default;
        }

        await EnsureAsync(response, path, ct);
        return await response.Content.ReadFromJsonAsync<T>(Json, ct);
    }

    public async Task<T?> PostAsync<T>(string path, object body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path)
        {
            Content = JsonContent.Create(body, body.GetType(), options: Json),
        };
        using var response = await SendAsync(request, ct);
        await EnsureAsync(response, path, ct);
        return response.StatusCode == HttpStatusCode.Accepted || response.Content.Headers.ContentLength == 0
            ? default
            : await response.Content.ReadFromJsonAsync<T>(Json, ct);
    }

    /// <summary>Envoie un flux brut (une assembly compilée, par exemple) et lit la réponse JSON.</summary>
    public async Task<T?> PostStreamAsync<T>(string path, Stream content, string contentType, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StreamContent(content) };
        request.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue(contentType);
        using var response = await SendAsync(request, ct);
        await EnsureAsync(response, path, ct);
        return await response.Content.ReadFromJsonAsync<T>(Json, ct);
    }

    /// <summary>
    /// Ouvre un artefact en lecture. Un artefact absent lève <see cref="FileNotFoundException"/>,
    /// comme le contrat de <c>IArtifactStore</c> l'exige — traduire ici évite que chaque appelant
    /// ait à connaître les codes HTTP.
    /// </summary>
    public async Task<Stream> OpenStreamAsync(string path, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        var response = await SendAsync(request, ct);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            response.Dispose();
            throw new FileNotFoundException($"Artefact introuvable : {path}");
        }

        await EnsureAsync(response, path, ct);
        return await response.Content.ReadAsStreamAsync(ct);
    }

    /// <summary>
    /// Le jeton est demandé <b>par requête</b> plutôt que posé une fois sur le client : un runner
    /// laissé ouvert une journée verrait sinon son jeton expirer en silence. La mise en cache est
    /// l'affaire de la bibliothèque d'identité, qui sait quand renouveler.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var token = await _tokens.GetAsync(ct);
        if (!string.IsNullOrWhiteSpace(token))
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return await _http.SendAsync(request, ct);
    }

    private static async Task EnsureAsync(HttpResponseMessage response, string path, CancellationToken ct)
    {
        if (response.IsSuccessStatusCode)
        {
            return;
        }

        var body = await response.Content.ReadAsStringAsync(ct);
        throw new InvalidOperationException(
            $"Governance refused '{path}' ({(int)response.StatusCode}): "
            + (string.IsNullOrWhiteSpace(body) ? response.ReasonPhrase : body.Trim()));
    }
}

/// <summary>Cycle de vie des runs, servi par le serveur.</summary>
public sealed class HttpRunLifecycleService : IRunLifecycleService
{
    private readonly RunnerGovernanceClient _client;

    public HttpRunLifecycleService(RunnerGovernanceClient client) => _client = client;

    public Task<Run> StartRunAsync(string workItemId, RunType type = RunType.Bug, string? summary = null, CancellationToken cancellationToken = default) =>
        Required(_client.PostAsync<Run>("runs", new StartRunRequest(workItemId, type, summary), cancellationToken));

    public Task<Run?> GetAsync(Guid runId, CancellationToken cancellationToken = default) =>
        _client.GetAsync<Run>($"runs/{runId}", nullOn404: true, cancellationToken);

    public Task<Run> TransitionAsync(Guid runId, RunState target, CancellationToken cancellationToken = default) =>
        Required(_client.PostAsync<Run>($"runs/{runId}/state", new TransitionRequest(target), cancellationToken));

    private static async Task<Run> Required(Task<Run?> call) =>
        await call ?? throw new InvalidOperationException("Governance returned nothing for this run.");
}

/// <summary>
/// Journal I5 tenu par le serveur. L'<see cref="ActionLogEntry.Actor"/> n'est pas envoyé : le
/// serveur l'estampille depuis le jeton et refuserait de toute façon celui du poste.
/// </summary>
public sealed class HttpActionLogStore : IActionLogStore
{
    private readonly RunnerGovernanceClient _client;

    public HttpActionLogStore(RunnerGovernanceClient client) => _client = client;

    public async Task<ActionLogEntry> AppendAsync(ActionLogEntry entry, CancellationToken cancellationToken = default)
    {
        entry.Actor = null;
        return await _client.PostAsync<ActionLogEntry>("journal", entry, cancellationToken) ?? entry;
    }

    public async Task<IReadOnlyList<ActionLogEntry>> GetByRunAsync(Guid runId, CancellationToken cancellationToken = default) =>
        await _client.GetAsync<List<ActionLogEntry>>($"journal/{runId}", nullOn404: false, cancellationToken) ?? [];

    /// <summary>
    /// Le runner mince n'a pas a repondre a cette question : la base de connaissance est servie par
    /// le connecteur heberge, et c'est lui qui sait ce qui a ete ecrit. Rendre null dit « aucune
    /// ecriture connue d'ici » plutot que d'inventer une reponse.
    /// </summary>
    public Task<string?> LastWriteToolSinceAsync(DateTime sinceUtc, CancellationToken cancellationToken = default) =>
        Task.FromResult<string?>(null);
}

/// <summary>Compteurs de consommation, tenus par le serveur.</summary>
public sealed class HttpUsageRecorder : IUsageRecorder
{
    private readonly RunnerGovernanceClient _client;

    public HttpUsageRecorder(RunnerGovernanceClient client) => _client = client;

    public Task RecordAsync(
        UsageKind kind, decimal quantity, string unit, Guid? runId = null,
        string? workItemId = null, string? metadataJson = null, CancellationToken cancellationToken = default) =>
        _client.PostAsync<object>("usage", new UsageRequest(kind, quantity, unit, runId, workItemId, metadataJson), cancellationToken);
}

/// <summary>
/// Dépôts de code source du client.
///
/// <para><b>Le seul endroit où la forme de l'interface a coûté quelque chose.</b>
/// <see cref="ISourceRepoProvider.GetSourceRepos"/> est <b>synchrone</b> : appeler le réseau depuis
/// un accesseur à chaque invocation serait indéfendable. La liste est donc chargée <b>une fois</b>,
/// à la première demande, puis conservée — elle ne change qu'à l'onboarding. Un échec de chargement
/// est propagé plutôt qu'aplati en liste vide : « aucun dépôt déclaré » et « je n'ai pas pu
/// demander » appellent des gestes opposés.</para>
/// </summary>
public sealed class HttpSourceRepoProvider : ISourceRepoProvider
{
    private readonly Lazy<IReadOnlyList<SourceRepo>> _repos;

    public HttpSourceRepoProvider(RunnerGovernanceClient client) =>
        _repos = new Lazy<IReadOnlyList<SourceRepo>>(() =>
            client.GetAsync<List<SourceRepo>>("source-repos", nullOn404: false, CancellationToken.None)
                .GetAwaiter().GetResult() ?? []);

    public IReadOnlyList<SourceRepo> GetSourceRepos() => _repos.Value;
}

/// <summary>
/// Le depot de livraison du client, demande au serveur. Le poste ne le devine pas : il n'a ni
/// organisation, ni projet, ni secret (ADR-016).
/// </summary>
public sealed class HttpDeliveryRepoProvider : IDeliveryRepoProvider
{
    private readonly Lazy<DeliveryRepo?> _repo;

    public HttpDeliveryRepoProvider(RunnerGovernanceClient client) =>
        _repo = new Lazy<DeliveryRepo?>(() =>
            client.GetAsync<DeliveryRepo>("delivery-repo", nullOn404: true, CancellationToken.None)
                .GetAwaiter().GetResult());

    public DeliveryRepo? GetDeliveryRepo() => _repo.Value;
}

/// <summary>
/// La gate d'écriture, arbitrée par le serveur (ADR-016).
///
/// <para><b>Ce que cette classe ne fait PAS</b> est le point important : elle ne vérifie rien
/// elle-même. Les approbations vivent dans le plan de contrôle, hors de portée du poste ; un runner
/// qui trancherait localement rendrait la gate aussi solide que la machine qui l'exécute. Il
/// demande, le serveur répond, et un refus est relayé <b>mot pour mot</b>.</para>
///
/// <para><see cref="RecordApprovalAsync"/> et <see cref="VerifyApprovalAsync"/> ne sont pas
/// exposés depuis un poste : approuver un plan est un geste humain, qui se fait devant le
/// consultant sur le connecteur hébergé. Les appeler ici est une erreur de conception, pas un cas
/// à gérer — d'où le refus explicite plutôt qu'un silence.</para>
/// </summary>
public sealed class HttpApprovalService : IApprovalService
{
    private readonly RunnerGovernanceClient _client;

    public HttpApprovalService(RunnerGovernanceClient client) => _client = client;

    public async Task EnsureWriteAllowedAsync(
        Guid runId, string planHash, string toolName, CancellationToken cancellationToken = default)
    {
        var verdict = await _client.PostAsync<VerifyWriteResponse>(
            "approvals/verify", new VerifyWriteRequest(runId, planHash, toolName), cancellationToken);

        if (verdict is null || !verdict.Allowed)
        {
            // Le motif du serveur est relayé tel quel : c'est lui qui sait POURQUOI il refuse, et
            // le reformuler ici ferait diverger deux textes pour une même règle.
            throw new ApprovalRequiredException(runId, toolName,
                verdict?.Reason ?? "the server did not confirm the approval");
        }
    }

    public Task<ApprovalRecord> RecordApprovalAsync(
        Guid runId, ApprovalGate gate, string planJson, string approvedBy, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(
            "Approving a plan happens in front of the consultant, on the hosted connector — not from a workstation.");

    public Task<ApprovalVerification> VerifyApprovalAsync(
        Guid runId, string planHash, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException(
            "Approval verification is read on the hosted connector — not from a workstation.");
}

/// <summary>Verdict rendu par le serveur sur la gate d'écriture.</summary>
public sealed record VerifyWriteResponse(bool Allowed, string? Reason);

/// <summary>
/// Les artefacts du poste, écrits par le serveur (ADR-016).
///
/// <para>La machine ne touche jamais le compte de stockage : lui accorder un accès données
/// contredirait « une URL et un jeton », et ajouterait une seconde porte à surveiller pour chaque
/// consultant. C'est ce chemin qui permet à l'assembly compilée sur le poste d'atteindre le
/// serveur qui l'enregistre dans Dataverse.</para>
/// </summary>
public sealed class HttpArtifactStore : IArtifactStore
{
    private readonly RunnerGovernanceClient _client;

    public HttpArtifactStore(RunnerGovernanceClient client) => _client = client;

    public async Task<string> SaveAsync(
        ArtifactLocation location, Stream content,
        string contentType = "application/octet-stream", CancellationToken cancellationToken = default)
    {
        var chemin = $"artifacts/{Uri.EscapeDataString(location.WorkItemId)}/{location.RunId}/{location.Name}";
        var reponse = await _client.PostStreamAsync<ArtifactReference>(chemin, content, contentType, cancellationToken);
        return reponse?.Reference
            ?? throw new InvalidOperationException($"The server did not confirm archiving of '{location.Name}'.");
    }

    public Task<Stream> OpenReadAsync(string reference, CancellationToken cancellationToken = default) =>
        _client.OpenStreamAsync($"artifacts/{reference}", cancellationToken);

    public async Task<bool> ExistsAsync(string reference, CancellationToken cancellationToken = default)
    {
        try
        {
            using var flux = await OpenReadAsync(reference, cancellationToken);
            return true;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
    }
}

/// <summary>Référence rendue par le serveur après archivage.</summary>
public sealed record ArtifactReference(string Reference);
