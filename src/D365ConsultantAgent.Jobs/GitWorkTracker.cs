using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.Jobs;

/// <summary>Code index settings (D365ConsultantAgent:CodeIndex): repos to index and the local clone cache.</summary>
public sealed class CodeIndexOptions
{
    public const string SectionName = "D365ConsultantAgent:CodeIndex";

    /// <summary>Repository URLs (Azure DevOps https or local paths) to clone and index.</summary>
    public string[] Repos { get; set; } = [];

    /// <summary>Local clone cache root. Defaults to a d365agent-repos folder under temp.</summary>
    public string? WorkRoot { get; set; }
}

/// <summary>
/// <see cref="IWorkTracker"/> on the git CLI + Azure DevOps REST (F-301): repository working
/// copies (clone on first use, fetch+reset afterwards — credential manager in dev, PAT when
/// the Ado section is configured), pull requests and work item updates. No ADO SDK package:
/// two REST calls over HttpClient keep the dependency surface flat.
/// </summary>
public class GitWorkTracker : IWorkTracker
{
    private readonly string _workRoot;
    private readonly AdoOptions _ado;
    private readonly HttpClient _http;

    public GitWorkTracker(CodeIndexOptions options, AdoOptions? ado = null, HttpClient? http = null)
    {
        _workRoot = string.IsNullOrWhiteSpace(options.WorkRoot)
            ? Path.Combine(Path.GetTempPath(), "d365agent-repos")
            : options.WorkRoot!;
        _ado = ado ?? new AdoOptions();
        _http = http ?? new HttpClient();
    }

    public async Task<WorkTrackerPullRequest> CreatePullRequestAsync(
        WorkTrackerPullRequestSpec spec, CancellationToken cancellationToken = default)
    {
        EnsureAdoConfigured();
        if (spec.Files is { Count: > 0 })
        {
            // Hôte sans copie de travail (serveur hébergé) : on pousse le contenu par l'API REST.
            await PushFilesAsync(spec, cancellationToken);
        }
        else if (!string.IsNullOrWhiteSpace(spec.RepoPath))
        {
            await PushBranchAsync(spec.RepoPath, spec.SourceBranch, cancellationToken);
        }

        // Ni copie de travail, ni fichiers : la branche est DEJA sur le distant. C'est le cas du
        // code plugin (#97), pousse par commit_files bien avant la livraison — il ne reste qu'a
        // demander sa revue.
        var repo = string.IsNullOrWhiteSpace(spec.Repo) ? _ado.Repo : spec.Repo;
        var baseUrl = $"{_ado.OrgUrl!.TrimEnd('/')}/{_ado.Project}/_apis/git/repositories/{repo}";

        // La cible n'est pas toujours celle des customizations : un depot de code a sa propre
        // branche par defaut, et la deviner reviendrait a ouvrir la PR sur une branche inexistante.
        var targetBranch = string.IsNullOrWhiteSpace(spec.TargetBranch)
            ? await DefaultBranchAsync(baseUrl, cancellationToken)
            : spec.TargetBranch;

        // An active PR for the same source/target is reused (idempotent replays).
        var existing = await GetJsonAsync(
            $"{baseUrl}/pullrequests?searchCriteria.status=active&searchCriteria.sourceRefName=refs/heads/{spec.SourceBranch}&api-version=7.1",
            cancellationToken);
        if (existing.GetProperty("count").GetInt32() > 0)
        {
            var reused = existing.GetProperty("value")[0];
            return new WorkTrackerPullRequest(
                reused.GetProperty("pullRequestId").GetInt32(), PullRequestWebUrl(reused), spec.SourceBranch, Created: false);
        }

        var payload = JsonSerializer.Serialize(new
        {
            sourceRefName = $"refs/heads/{spec.SourceBranch}",
            targetRefName = $"refs/heads/{targetBranch}",
            title = spec.Title,
            description = Truncate(spec.Description, 3800),
        });
        var created = await SendJsonAsync(HttpMethod.Post, $"{baseUrl}/pullrequests?api-version=7.1", payload, cancellationToken);

        return new WorkTrackerPullRequest(
            created.GetProperty("pullRequestId").GetInt32(), PullRequestWebUrl(created), spec.SourceBranch, Created: true);
    }

    public async Task<bool?> RepositoryExistsAsync(string repo, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repo) || string.IsNullOrWhiteSpace(_ado.OrgUrl) || string.IsNullOrWhiteSpace(_ado.Project))
        {
            return null;
        }

        try
        {
            // Une sonde d'existence : un 404 est une reponse, pas une panne.
            return await ExistsAsync(
                $"{_ado.OrgUrl!.TrimEnd('/')}/{_ado.Project}/_apis/git/repositories/{Uri.EscapeDataString(repo)}?api-version=7.1",
                cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Reseau, jeton, droits : on ne sait pas. Le dire vaut mieux que de conclure a tort
            // qu'un depot bien reel n'existe pas.
            return null;
        }
    }

    public async Task<WorkTrackerCreatedWorkItem> CreateWorkItemAsync(
        WorkTrackerNewWorkItem spec, CancellationToken cancellationToken = default)
    {
        EnsureAdoConfigured();

        var operations = new List<object>
        {
            new { op = "add", path = "/fields/System.Title", value = spec.Title },
            new { op = "add", path = "/fields/System.Description", value = spec.Description },
        };

        // Le lien vers le ticket d'origine : sans lui, un ticket cree par l'outil arrive dans le
        // backlog du client sans qu'on puisse dire d'ou il sort.
        if (!string.IsNullOrWhiteSpace(spec.RelatedToWorkItemId))
        {
            operations.Add(new
            {
                op = "add",
                path = "/relations/-",
                value = new
                {
                    rel = "System.LinkTypes.Related",
                    url = $"{_ado.OrgUrl!.TrimEnd('/')}/{_ado.Project}/_apis/wit/workItems/{spec.RelatedToWorkItemId}",
                },
            });
        }

        // AUCUN System.State ici, et c'est l'invariant de ce tool : le ticket nait dans l'etat
        // initial du processus, celui qui dit « personne ne l'a encore regarde ». C'est ce qui
        // empeche l'agent de se donner du travail a lui-meme puis de le relire comme une consigne.
        var cree = await SendJsonAsync(
            HttpMethod.Post,
            $"{_ado.OrgUrl!.TrimEnd('/')}/{_ado.Project}/_apis/wit/workitems/${Uri.EscapeDataString(spec.Type)}?api-version=7.1",
            JsonSerializer.Serialize(operations), cancellationToken,
            contentType: "application/json-patch+json");

        var id = cree.GetProperty("id").GetInt32().ToString();
        var champs = cree.GetProperty("fields");
        return new WorkTrackerCreatedWorkItem(
            id,
            champs.TryGetProperty("System.WorkItemType", out var type) ? type.GetString() ?? spec.Type : spec.Type,
            champs.TryGetProperty("System.State", out var etat) ? etat.GetString() ?? string.Empty : string.Empty,
            $"{_ado.OrgUrl!.TrimEnd('/')}/{_ado.Project}/_workitems/edit/{id}");
    }

    public async Task<WorkTrackerWorkItemUpdate> UpdateWorkItemAsync(
        WorkTrackerWorkItemSpec spec, CancellationToken cancellationToken = default)
    {
        EnsureAdoConfigured();

        // Traceability first, and ALONE. Azure DevOps rejects a whole json-patch document when one
        // operation is invalid, so bundling the state with the comment and the PR link meant a state
        // that does not exist in the project's process took the entire delivery record down with it:
        // no comment, no PR link on the ticket, for a configuration detail (seen on WI 171 — an
        // Issue in a Basic process, configured with 'Resolved' which belongs to Agile).
        var operations = new List<object>
        {
            new { op = "add", path = "/fields/System.History", value = spec.Comment },
        };

        // Le titre voyage AVEC le commentaire : les deux disent la meme chose — ce que la livraison
        // a etabli — et un titre refuse sans commentaire laisserait le ticket muet.
        if (!string.IsNullOrWhiteSpace(spec.Title))
        {
            operations.Add(new { op = "add", path = "/fields/System.Title", value = spec.Title });
        }

        var itemUrl = $"{_ado.OrgUrl!.TrimEnd('/')}/{_ado.Project}/_apis/wit/workitems/{spec.WorkItemId}?api-version=7.1";
        await SendJsonAsync(
            HttpMethod.Patch, itemUrl, JsonSerializer.Serialize(operations), cancellationToken,
            contentType: "application/json-patch+json");

        // Le lien de PR voyage dans SON patch, apres le commentaire (#98). Groupes, un lien deja
        // pose — cas normal d'une livraison rejouee — faisait rejeter tout le document, et le compte
        // rendu partait avec. Meme lecon que l'etat plus bas : ce qui peut etre refuse voyage seul.
        var alreadyLinked = false;
        var liens = new List<WorkTrackerPullRequestLink>();
        if (spec.PullRequestId is not null)
        {
            liens.Add(new WorkTrackerPullRequestLink(spec.PullRequestId.Value));
        }

        liens.AddRange(spec.PullRequests ?? []);

        foreach (var lien in liens)
        {
            // ArtifactLink vstfs:///Git/PullRequestId/<projectId>%2F<repoId>%2F<prId>. Le depot fait
            // partie de l'adresse : lier la PR du code avec l'identifiant du depot des
            // customizations produirait un lien qui s'affiche et ne mene nulle part.
            var depot = string.IsNullOrWhiteSpace(lien.Repo) ? _ado.Repo : lien.Repo;
            var repository = await GetJsonAsync(
                $"{_ado.OrgUrl!.TrimEnd('/')}/{_ado.Project}/_apis/git/repositories/{depot}?api-version=7.1",
                cancellationToken);
            var projectId = repository.GetProperty("project").GetProperty("id").GetString();
            var repoId = repository.GetProperty("id").GetString();
            var patch = JsonSerializer.Serialize(new[]
            {
                new
                {
                    op = "add",
                    path = "/relations/-",
                    value = new
                    {
                        rel = "ArtifactLink",
                        url = $"vstfs:///Git/PullRequestId/{projectId}%2F{repoId}%2F{lien.Id}",
                        attributes = new { name = "Pull Request" },
                    },
                },
            });

            try
            {
                await SendJsonAsync(
                    HttpMethod.Patch, itemUrl, patch, cancellationToken, contentType: "application/json-patch+json");
            }
            catch (Exception ex) when (ex is not OperationCanceledException && IsRelationAlreadyExists(ex))
            {
                // Le lien voulu existe : l'objectif est atteint, ce n'est pas un echec. Un G2 doit
                // pouvoir se rejouer — c'est le geste meme d'une livraison corrigee.
                alreadyLinked = true;
            }
        }

        if (string.IsNullOrWhiteSpace(spec.State))
        {
            // Ne rien tenter est le bon geste (ADR-018) — mais le taire laisserait croire que l'etat a
            // ete pose. « Non tente » et « refuse » demandent deux actions differentes : configurer,
            // ou corriger la valeur configuree.
            return new WorkTrackerWorkItemUpdate(
                spec.WorkItemId, null, liens.Count > 0,
                StateApplied: false,
                PullRequestAlreadyLinked: alreadyLinked,
                StateError: "No delivery state is configured for this client, so the work item state was "
                    + "left untouched — the comment and the pull request link were applied. Set it in the "
                    + "console (client → Azure DevOps → work item state at delivery) if you want D365ConsultantAgent "
                    + "to move the ticket.");
        }

        // The state travels in its own patch: it is the only part that may legitimately be refused,
        // and by then the delivery is already recorded on the ticket.
        try
        {
            await SendJsonAsync(
                HttpMethod.Patch, itemUrl,
                JsonSerializer.Serialize(new[] { new { op = "add", path = "/fields/System.State", value = spec.State } }),
                cancellationToken,
                contentType: "application/json-patch+json");

            return new WorkTrackerWorkItemUpdate(
                spec.WorkItemId, spec.State, liens.Count > 0,
                PullRequestAlreadyLinked: alreadyLinked);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A raw 400 leaves the consultant guessing. Naming the states this ticket actually
            // accepts turns the failure into the fix.
            var allowed = await TryGetAllowedStatesAsync(spec.WorkItemId, cancellationToken);
            var hint = allowed.Count == 0
                ? string.Empty
                : $" This work item accepts: {string.Join(", ", allowed)}.";

            return new WorkTrackerWorkItemUpdate(
                spec.WorkItemId, spec.State, liens.Count > 0,
                StateApplied: false,
                PullRequestAlreadyLinked: alreadyLinked,
                StateError: $"State '{spec.State}' was refused by Azure DevOps.{hint} "
                    + "The delivery comment and the pull request link were applied. "
                    + "Fix the client's delivery state setting in the console, or pass an explicit state.");
        }
    }

    /// <summary>
    /// Azure DevOps refuse un lien deja pose par un 400 <c>RelationAlreadyExistsException</c>. On
    /// reconnait la cle plutot que le libelle : le message est localise, la cle non.
    /// </summary>
    private static bool IsRelationAlreadyExists(Exception ex)
    {
        for (Exception? courant = ex; courant is not null; courant = courant.InnerException)
        {
            if (courant.Message.Contains("RelationAlreadyExists", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>La branche par defaut du depot, sans le prefixe <c>refs/heads/</c>.</summary>
    private async Task<string> DefaultBranchAsync(string repoBaseUrl, CancellationToken cancellationToken)
    {
        var depot = await GetJsonAsync($"{repoBaseUrl}?api-version=7.1", cancellationToken);
        var defaut = depot.TryGetProperty("defaultBranch", out var b) ? b.GetString() : null;
        return string.IsNullOrWhiteSpace(defaut) ? "main" : defaut!.Replace("refs/heads/", string.Empty);
    }

    /// <summary>
    /// States accepted by this work item's type, for a refusal message that says what to do.
    /// Best effort: a failure here must not mask the refusal it is trying to explain.
    /// </summary>
    private async Task<IReadOnlyList<string>> TryGetAllowedStatesAsync(
        string workItemId, CancellationToken cancellationToken)
    {
        try
        {
            var item = await GetWorkItemAsync(workItemId, cancellationToken);
            if (item is null || string.IsNullOrWhiteSpace(item.Type))
            {
                return [];
            }

            var states = await GetJsonAsync(
                $"{_ado.OrgUrl!.TrimEnd('/')}/{_ado.Project}/_apis/wit/workitemtypes/{Uri.EscapeDataString(item.Type)}/states?api-version=7.1",
                cancellationToken);

            return states.GetProperty("value").EnumerateArray()
                .Select(s => s.TryGetProperty("name", out var name) ? name.GetString() : null)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Select(name => name!)
                .ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return [];
        }
    }

    public async Task<WorkTrackerWorkItem?> GetWorkItemAsync(string workItemId, CancellationToken cancellationToken = default)
    {
        EnsureAdoConfigured();
        ArgumentException.ThrowIfNullOrWhiteSpace(workItemId);

        const string fields = "System.State,System.WorkItemType,System.Title,System.Description";
        var url = $"{_ado.OrgUrl!.TrimEnd('/')}/{_ado.Project}/_apis/wit/workitems/{Uri.EscapeDataString(workItemId)}?fields={fields}&api-version=7.1";
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($":{await _ado.GetPatAsync(cancellationToken)}")));
        using var response = await _http.SendAsync(request, cancellationToken);
        if (response.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            return null; // absent : réponse, pas erreur (F-705 décide ensuite quoi dire à l'appelant)
        }

        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Azure DevOps call GET {url} failed ({(int)response.StatusCode}): {Truncate(body, 500)}");
        }

        var fieldsElement = JsonDocument.Parse(body).RootElement.GetProperty("fields");
        string Field(string name) =>
            fieldsElement.TryGetProperty(name, out var value) ? value.GetString() ?? string.Empty : string.Empty;

        return new WorkTrackerWorkItem(
            workItemId, Field("System.State"), Field("System.WorkItemType"),
            Field("System.Title"), Field("System.Description"));
    }

    /// <summary>
    /// Crée (ou met à jour) la branche et y publie les fichiers **sans git**, via l'API REST
    /// d'Azure DevOps. C'est ce qui rend la livraison possible depuis un hôte qui n'a ni binaire
    /// git ni copie de travail — le cas d'App Service, et le bon modèle pour un service hébergé :
    /// aucun état sur le disque, donc rien à partager entre instances ni à restaurer au
    /// redémarrage. Rejouable : si la branche existe déjà, on repart de sa tête et les fichiers
    /// présents sont modifiés plutôt qu'ajoutés.
    /// </summary>
    protected virtual async Task PushFilesAsync(
        WorkTrackerPullRequestSpec spec, CancellationToken cancellationToken)
    {
        var baseUrl = $"{_ado.OrgUrl!.TrimEnd('/')}/{_ado.Project}/_apis/git/repositories/{_ado.Repo}";

        var sourceRef = await GetJsonAsync(
            $"{baseUrl}/refs?filter=heads/{spec.SourceBranch}&api-version=7.1", cancellationToken);
        var branchExists = sourceRef.GetProperty("count").GetInt32() > 0;

        string baseObjectId;
        if (branchExists)
        {
            baseObjectId = sourceRef.GetProperty("value")[0].GetProperty("objectId").GetString()!;
        }
        else
        {
            var targetRef = await GetJsonAsync(
                $"{baseUrl}/refs?filter=heads/{spec.TargetBranch}&api-version=7.1", cancellationToken);
            if (targetRef.GetProperty("count").GetInt32() == 0)
            {
                throw new InvalidOperationException(
                    $"Target branch '{spec.TargetBranch}' does not exist in repository '{_ado.Repo}'.");
            }

            baseObjectId = targetRef.GetProperty("value")[0].GetProperty("objectId").GetString()!;
        }

        // Sur une branche existante, un fichier déjà présent doit être « edit » et non « add ».
        var existingPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (branchExists)
        {
            foreach (var path in spec.Files!.Keys)
            {
                if (await ExistsAsync(
                    $"{baseUrl}/items?path={Uri.EscapeDataString(path)}&versionDescriptor.version={spec.SourceBranch}&api-version=7.1",
                    cancellationToken))
                {
                    existingPaths.Add(path);
                }
            }
        }

        var changes = spec.Files!.Select(file => new
        {
            changeType = existingPaths.Contains(file.Key) ? "edit" : "add",
            item = new { path = file.Key.StartsWith('/') ? file.Key : $"/{file.Key}" },
            newContent = new { content = file.Value, contentType = "rawtext" },
        }).ToArray();

        var payload = JsonSerializer.Serialize(new
        {
            refUpdates = new[]
            {
                new { name = $"refs/heads/{spec.SourceBranch}", oldObjectId = baseObjectId },
            },
            commits = new[]
            {
                new { comment = $"D365ConsultantAgent: {spec.Title}", changes },
            },
        });

        await SendJsonAsync(HttpMethod.Post, $"{baseUrl}/pushes?api-version=7.1", payload, cancellationToken);
    }

    /// <summary>Pushes the branch with the PAT (overridable seam for unit tests).</summary>
    protected virtual async Task PushBranchAsync(string repoPath, string branch, CancellationToken cancellationToken)
    {
        var basic = Convert.ToBase64String(Encoding.ASCII.GetBytes($":{await _ado.GetPatAsync(cancellationToken)}"));
        await RunGitAsync(repoPath,
        [
            "-c", $"http.extraHeader=Authorization: Basic {basic}",
            "push", "--force", "origin", $"{branch}:{branch}",
        ], cancellationToken);
    }

    private void EnsureAdoConfigured()
    {
        if (!_ado.IsConfigured)
        {
            throw new InvalidOperationException(
                "Azure DevOps is not configured: set the 'Ado' section (OrgUrl, Project, Repo, Pat — PAT via user-secrets or env vars, scopes Code R&W + Work Items R&W).");
        }
    }

    /// <summary>
    /// L'adresse web de la pull request, batie sur le depot que <b>la reponse</b> nomme — pas sur
    /// celui de la configuration.
    ///
    /// <para>Depuis #97 une livraison ouvre deux pull requests, dans deux depots differents. Le
    /// nom configure ne vaut donc plus pour les deux : la PR du code s'annoncait sous l'adresse du
    /// depot des customizations, qui envoie le relecteur sur un 404. Constate le 14/08/2026 en
    /// verifiant le correctif sur le run 200.</para>
    /// </summary>
    private string PullRequestWebUrl(JsonElement pullRequest)
    {
        var depot = pullRequest.TryGetProperty("repository", out var repository)
            && repository.TryGetProperty("name", out var nom)
            ? nom.GetString()
            : null;

        return $"{_ado.OrgUrl!.TrimEnd('/')}/{_ado.Project}/_git/{depot ?? _ado.Repo}"
            + $"/pullrequest/{pullRequest.GetProperty("pullRequestId").GetInt32()}";
    }

    // #178 — ce texte est ajoute a une description de pull request ou a un commentaire de ticket :
    // il part chez le client et y reste. Il etait en francais, au milieu d'un contenu anglais.
    private static string Truncate(string value, int max) =>
        value.Length <= max ? value : value[..max] + "\n\n… (truncated — full report in the run artifact)";

    /// <summary>Sonde d'existence : un 404 est une réponse, pas une erreur — donc pas d'exception.</summary>
    private async Task<bool> ExistsAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($":{await _ado.GetPatAsync(cancellationToken)}")));
        using var response = await _http.SendAsync(request, cancellationToken);
        return response.IsSuccessStatusCode;
    }

    private async Task<JsonElement> GetJsonAsync(string url, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        return await ExecuteAsync(request, cancellationToken);
    }

    private async Task<JsonElement> SendJsonAsync(
        HttpMethod method, string url, string json, CancellationToken cancellationToken, string contentType = "application/json")
    {
        using var request = new HttpRequestMessage(method, url)
        {
            Content = new StringContent(json, Encoding.UTF8, contentType),
        };
        return await ExecuteAsync(request, cancellationToken);
    }

    private async Task<JsonElement> ExecuteAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($":{await _ado.GetPatAsync(cancellationToken)}")));
        using var response = await _http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException(
                $"Azure DevOps call {request.Method} {request.RequestUri} failed ({(int)response.StatusCode}): {Truncate(body, 500)}");
        }

        return JsonDocument.Parse(body).RootElement.Clone();
    }

    public async Task<string> CloneOrUpdateRepoAsync(
        string repoUrl, string? branch = null, bool discardLocalChanges = true,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repoUrl);
        Directory.CreateDirectory(_workRoot);

        var localPath = Path.Combine(_workRoot, LocalFolderName(repoUrl));

        if (Directory.Exists(Path.Combine(localPath, ".git")))
        {
            await RunGitAsync(localPath, ["fetch", "--all", "--prune"], cancellationToken);

            if (!discardLocalChanges)
            {
                // Rafraîchir suffit : la copie porte du travail en cours, et le recaler de force
                // l'effacerait. C'est le point de bascule du défaut du 03/08 — voir IWorkTracker.
                return localPath;
            }

            var target = branch is null ? "origin/HEAD" : $"origin/{branch}";

            try
            {
                await RunGitAsync(localPath, ["reset", "--hard", target], cancellationToken);
            }
            catch (InvalidOperationException ex) when (MentionsMissingRevision(ex.Message))
            {
                // Rien à quoi se recaler : le dépôt distant n'a aucun commit. Même raison que dans
                // le clone plus bas — c'est l'état d'un client fraîchement onboardé, pas une anomalie.
                // On garde la copie de travail telle quelle ; le premier commit du ticket fera l'origine.
            }

            return localPath;
        }

        // Cloner sur la branche demandée quand elle existe…
        List<string> arguments = ["clone"];
        if (branch is not null)
        {
            arguments.AddRange(["--branch", branch]);
        }

        arguments.AddRange([repoUrl, localPath]);

        try
        {
            await RunGitAsync(workingDirectory: null, arguments, cancellationToken);
        }
        catch (InvalidOperationException ex) when (branch is not null && MentionsMissingBranch(ex.Message))
        {
            // …et retomber sur un clone simple quand elle n'existe pas.
            //
            // Un dépôt **vierge** n'a aucune branche : c'est exactement l'état d'un client qu'on
            // vient d'onboarder, et le premier plugin y atterrit forcément. Refuser là serait
            // refuser le premier ticket de chaque nouveau client. La branche du ticket sera créée
            // ensuite, et le premier commit lui donnera son point de départ.
            //
            // Constaté le 03/08/2026 en jouant T5 : « fatal: Remote branch main not found in
            // upstream origin » sur un dépôt sans commit.
            await RunGitAsync(workingDirectory: null, ["clone", repoUrl, localPath], cancellationToken);
        }

        return localPath;
    }

    /// <summary>
    /// Reconnaît le refus de git quand la branche demandée n'existe pas — le cas d'un dépôt vierge.
    /// On lit le message parce que git rend le même code de sortie (128) pour des causes très
    /// différentes : y répondre sans distinguer masquerait un vrai problème d'accès.
    /// </summary>
    private static bool MentionsMissingBranch(string message) =>
        message.Contains("Remote branch", StringComparison.OrdinalIgnoreCase)
        && message.Contains("not found", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Reconnaît « la référence demandée n'existe pas » — un dépôt distant sans aucun commit. Là
    /// encore on lit le message plutôt que le code de sortie : git rend 128 pour des causes très
    /// différentes, et les confondre reviendrait à ignorer un vrai problème d'accès.
    /// </summary>
    private static bool MentionsMissingRevision(string message) =>
        message.Contains("unknown revision", StringComparison.OrdinalIgnoreCase)
        || message.Contains("ambiguous argument", StringComparison.OrdinalIgnoreCase);

    public async Task<IReadOnlyList<RepositoryFile>> ReadRepositoryFilesAsync(
        string repo,
        string branch,
        IReadOnlyCollection<string> extensions,
        CancellationToken cancellationToken = default)
    {
        EnsureAdoConfigured();
        ArgumentException.ThrowIfNullOrWhiteSpace(repo);

        var baseUrl = $"{_ado.OrgUrl!.TrimEnd('/')}/{_ado.Project}/_apis/git/repositories/{Uri.EscapeDataString(repo)}";
        var version = string.IsNullOrWhiteSpace(branch) ? "main" : branch;

        // On demande la RACINE de la branche, uniquement pour obtenir l'identifiant de son arbre.
        //
        // #119 : la version précédente demandait ici `items?recursionLevel=Full` en espérant
        // l'arborescence entière. **Azure DevOps répond alors la racine SEULE** — un unique élément
        // `isFolder`, sans erreur. Le filtre sur les blobs ne trouvait donc jamais rien, et l'index
        // de code rendait zéro fichier pour tous les dépôts, toutes branches, tous clients, depuis
        // l'origine. Mesuré le 19/08/2026 sur `D365ConsultantAgentTest2` : la même branche rend 5 fichiers .cs
        // par l'API `trees`, et la racine seule par `items?recursionLevel=Full`.
        var racine = await GetJsonAsync(
            $"{baseUrl}/items?path=/&versionDescriptor.version={Uri.EscapeDataString(version)}"
            + "&versionDescriptor.versionType=branch&api-version=7.1",
            cancellationToken);

        var treeId = racine.TryGetProperty("objectId", out var oid) ? oid.GetString() : null;
        if (string.IsNullOrWhiteSpace(treeId))
        {
            return [];
        }

        // L'arborescence aplatie en UN appel — `recursive=true`, lui, fonctionne. On ne rapatrie
        // que le contenu des fichiers qui nous intéressent : tout descendre pour n'indexer que les
        // sources serait un gâchis de bande passante, et le serveur hébergé n'a de toute façon pas
        // de disque pour l'accueillir.
        var tree = await GetJsonAsync(
            $"{baseUrl}/trees/{Uri.EscapeDataString(treeId!)}?recursive=true&api-version=7.1",
            cancellationToken);

        if (!tree.TryGetProperty("treeEntries", out var entries) || entries.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        // `trees` nomme le chemin `relativePath`, pas `path` — et il est relatif à la racine, donc
        // sans « / » initial.
        var wanted = entries.EnumerateArray()
            .Where(e => e.TryGetProperty("gitObjectType", out var type)
                && string.Equals(type.GetString(), "blob", StringComparison.OrdinalIgnoreCase))
            .Select(e => e.TryGetProperty("relativePath", out var path) ? path.GetString() : null)
            .Where(path => !string.IsNullOrWhiteSpace(path)
                && extensions.Any(ext => path!.EndsWith(ext, StringComparison.OrdinalIgnoreCase)))
            .Select(path => path!)
            .ToList();

        var files = new List<RepositoryFile>(wanted.Count);
        foreach (var path in wanted)
        {
            // Chemin absolu pour la lecture — `trees` rend du relatif, `items` attend la convention
            // Azure DevOps avec « / » initial.
            var content = await GetFileContentAsync(
                baseUrl, path.StartsWith('/') ? path : '/' + path, version, cancellationToken);

            if (content is not null)
            {
                files.Add(new RepositoryFile(path.TrimStart('/'), content));
            }
        }

        return files;
    }

    /// <summary>
    /// Contenu d'un fichier. Un fichier illisible (binaire déguisé, droit manquant, suppression
    /// entre l'arborescence et la lecture) est **ignoré** : indexer 99 fichiers vaut mieux que
    /// n'en indexer aucun parce que le centième pose problème.
    /// </summary>
    private async Task<string?> GetFileContentAsync(
        string baseUrl, string path, string version, CancellationToken cancellationToken)
    {
        var url = $"{baseUrl}/items?path={Uri.EscapeDataString(path)}"
            + $"&versionDescriptor.version={Uri.EscapeDataString(version)}&versionDescriptor.versionType=branch"
            + "&includeContent=true&$format=json&api-version=7.1";

        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.ASCII.GetBytes($":{await _ado.GetPatAsync(cancellationToken)}")));

        using var response = await _http.SendAsync(request, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return null;
        }

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
        return document.RootElement.TryGetProperty("content", out var content) ? content.GetString() : null;
    }

    private static string LocalFolderName(string repoUrl)
    {
        var name = repoUrl.TrimEnd('/').Split('/').Last();
        var safe = new string(name.Where(c => char.IsLetterOrDigit(c) || c is '-' or '_' or '.').ToArray());
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(repoUrl)))[..8].ToLowerInvariant();
        return $"{safe}-{hash}";
    }

    private static async Task RunGitAsync(string? workingDirectory, IReadOnlyList<string> arguments, CancellationToken cancellationToken)
    {
        var (exitCode, output) = await ProcessRunner.RunAsync(
            "git", arguments, workingDirectory, TimeSpan.FromMinutes(10), cancellationToken);
        if (exitCode != 0)
        {
            throw new InvalidOperationException(
                $"git {arguments[0]} failed (exit {exitCode}): {output[^Math.Min(output.Length, 800)..]}");
        }
    }
}
