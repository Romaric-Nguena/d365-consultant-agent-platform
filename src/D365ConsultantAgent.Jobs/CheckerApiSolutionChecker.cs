using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Dataverse;

namespace D365ConsultantAgent.Jobs;

/// <summary>
/// Solution Checker via l'**API Power Apps Checker** (REST) — sans `pac`, donc opérationnel sur
/// l'instance hébergée (App Service n'a pas le CLI, constat du 20/07/2026). Le flux suit la
/// documentation officielle : export de la FIX (SDK Dataverse) → jeton Entra pour la ressource
/// <c>api.advisor.powerapps.com</c> → upload → analyze → poll status → téléchargement du SARIF.
/// L'export, le parsing SARIF (<see cref="CheckerReportParser"/>) et le verdict par seuils sont
/// inchangés : seule la couche `pac` est remplacée.
/// </summary>
public sealed class CheckerApiSolutionChecker : ISolutionCheckerService
{
    private const string CheckerResource = "https://api.advisor.powerapps.com/";
    private const string RulesetName = "Solution Checker";

    private readonly IRunLifecycleService _runs;
    private readonly IDataverseGateway _dataverse;
    private readonly IArtifactStore _artifacts;
    private readonly IActionLogStore _journal;
    private readonly IUsageRecorder _usage;
    private readonly DataverseConnectionOptions _connection;
    private readonly CheckerOptions _options;
    private readonly HttpClient _http;

    public CheckerApiSolutionChecker(
        IRunLifecycleService runs,
        IDataverseGateway dataverse,
        IArtifactStore artifacts,
        IActionLogStore journal,
        IUsageRecorder usage,
        DataverseConnectionOptions connection,
        CheckerOptions options,
        HttpClient? http = null)
    {
        _runs = runs;
        _dataverse = dataverse;
        _artifacts = artifacts;
        _journal = journal;
        _usage = usage;
        _connection = connection;
        _options = options;
        _http = http ?? new HttpClient();
    }

    private string BaseUri => $"https://{_options.Geography}.api.advisor.powerapps.com";

    public async Task<SolutionCheckResult> RunCheckAsync(Guid runId, CancellationToken cancellationToken = default)
    {
        var run = await _runs.GetAsync(runId, cancellationToken) ?? throw new RunNotFoundException(runId);
        if (string.IsNullOrWhiteSpace(run.FixSolutionUniqueName))
        {
            throw new InvalidOperationException($"Run '{runId}' has no FIX solution yet: call create_fix_solution first.");
        }

        var fix = run.FixSolutionUniqueName;
        var solutionZip = await _dataverse.ExportSolutionAsync(fix, cancellationToken);

        var token = await AcquireTokenAsync(cancellationToken);
        var correlationId = Guid.NewGuid();
        var rulesetId = _options.RulesetId ?? await ResolveSolutionCheckerRulesetAsync(token, correlationId, cancellationToken);

        var uploadedSasUri = await UploadAsync(solutionZip, $"{fix}.zip", token, correlationId, cancellationToken);
        var statusUri = await StartAnalysisAsync(uploadedSasUri, rulesetId, token, correlationId, cancellationToken);
        var resultUri = await PollUntilFinishedAsync(statusUri, token, correlationId, cancellationToken);
        var sarifJson = await DownloadSarifAsync(resultUri, cancellationToken);

        // Archive the raw report first: the verdict must always be replayable.
        string reportRef;
        await using (var report = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(sarifJson)))
        {
            reportRef = await _artifacts.SaveAsync(
                new ArtifactLocation(run.WorkItemId, run.Id, $"checker/report-{DateTime.UtcNow:yyyyMMddHHmmss}.sarif.json"),
                report,
                "application/json",
                cancellationToken);
        }

        var (counts, issues) = CheckerReportParser.Parse(sarifJson);
        var blocking = CheckerReportParser.IsBlocking(counts);
        var result = new SolutionCheckResult(
            fix,
            blocking ? SolutionCheckResult.VerdictBlocked : SolutionCheckResult.VerdictPass,
            blocking,
            counts,
            issues.OrderByDescending(i => SeverityRank(i.Severity)).Take(10).ToList(),
            reportRef);

        await _journal.AppendAsync(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = "run_solution_checker",
            Outcome = ActionOutcome.Success,
            PayloadJson = JsonSerializer.Serialize(new { fix, result.Verdict, counts, reportRef }),
        }, cancellationToken);
        await _usage.RecordAsync(
            UsageKind.JobMinutes, 1, "run", run.Id, run.WorkItemId,
            $$"""{"tool":"run_solution_checker","verdict":"{{result.Verdict}}"}""",
            cancellationToken);

        return result;
    }

    /// <summary>
    /// Jeton app-only pour la ressource Checker. Même app registration que la connexion Dataverse
    /// (mode ClientSecret) : c'est ce que fait `pac auth create --applicationId/--clientSecret`.
    /// </summary>
    private async Task<string> AcquireTokenAsync(CancellationToken cancellationToken)
    {
        if (_connection.AuthMode != DataverseAuthMode.ClientSecret
            || _connection is not { ClientId: not null, ClientSecret: not null, TenantId: not null })
        {
            throw new InvalidOperationException(
                "The Solution Checker API needs an app registration: set Dataverse:AuthMode=ClientSecret with "
                + "ClientId, ClientSecret and TenantId. (UsernamePassword is not supported for the Checker API.)");
        }

        using var request = new HttpRequestMessage(
            HttpMethod.Post, $"https://login.microsoftonline.com/{_connection.TenantId}/oauth2/v2.0/token")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["client_id"] = _connection.ClientId!,
                ["client_secret"] = _connection.ClientSecret!,
                ["scope"] = $"{CheckerResource}.default",
                ["grant_type"] = "client_credentials",
            }),
        };
        using var response = await _http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Could not obtain a Checker API token: {response.StatusCode}. {Trim(body)}");
        }

        return JsonDocument.Parse(body).RootElement.GetProperty("access_token").GetString()!;
    }

    private async Task<string> ResolveSolutionCheckerRulesetAsync(string token, Guid correlationId, CancellationToken cancellationToken)
    {
        using var request = Authorized(HttpMethod.Get, $"{BaseUri}/api/ruleset?api-version=2.0", token, correlationId);
        using var response = await _http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Could not list Checker rulesets: {response.StatusCode}. {Trim(body)}");
        }

        foreach (var ruleset in JsonDocument.Parse(body).RootElement.EnumerateArray())
        {
            if (ruleset.TryGetProperty("name", out var name)
                && string.Equals(name.GetString(), RulesetName, StringComparison.OrdinalIgnoreCase)
                && ruleset.TryGetProperty("id", out var id))
            {
                return id.GetString()!;
            }
        }

        throw new InvalidOperationException(
            $"The '{RulesetName}' ruleset was not found. Set D365ConsultantAgent:Checker:RulesetId explicitly.");
    }

    private async Task<string> UploadAsync(
        byte[] zip, string fileName, string token, Guid correlationId, CancellationToken cancellationToken)
    {
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(zip);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/zip");
        content.Add(file, fileName, fileName);

        using var request = Authorized(HttpMethod.Post, $"{BaseUri}/api/upload?api-version=1.0", token, correlationId);
        request.Content = content;
        using var response = await _http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidOperationException($"Checker upload failed: {response.StatusCode}. {Trim(body)}");
        }

        var uris = JsonSerializer.Deserialize<string[]>(body);
        return uris is { Length: > 0 }
            ? uris[0]
            : throw new InvalidOperationException("Checker upload returned no SAS URI.");
    }

    private async Task<Uri> StartAnalysisAsync(
        string sasUri, string rulesetId, string token, Guid correlationId, CancellationToken cancellationToken)
    {
        using var request = Authorized(HttpMethod.Post, $"{BaseUri}/api/analyze?api-version=1.0", token, correlationId);
        request.Content = JsonContent.Create(new
        {
            ruleSets = new[] { new { id = rulesetId } },
            sasUriList = new[] { sasUri },
        });
        using var response = await _http.SendAsync(request, cancellationToken);
        if (response.StatusCode != HttpStatusCode.Accepted || response.Headers.Location is null)
        {
            var body = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new InvalidOperationException($"Checker analyze was not accepted: {response.StatusCode}. {Trim(body)}");
        }

        return response.Headers.Location;
    }

    private async Task<Uri> PollUntilFinishedAsync(
        Uri statusUri, string token, Guid correlationId, CancellationToken cancellationToken)
    {
        // Analyse : typiquement 1 à 5 min ; on interroge toutes les 15 s, borné à 15 min.
        var deadline = DateTime.UtcNow.AddMinutes(15);
        while (DateTime.UtcNow < deadline)
        {
            using var request = Authorized(HttpMethod.Get, statusUri.ToString(), token, correlationId);
            using var response = await _http.SendAsync(request, cancellationToken);
            var body = await response.Content.ReadAsStringAsync(cancellationToken);

            if (response.StatusCode == HttpStatusCode.OK)
            {
                var root = JsonDocument.Parse(body).RootElement;
                var status = root.GetProperty("status").GetString();
                if (status is "Failed")
                {
                    throw new InvalidOperationException($"Checker analysis failed on the server. {Trim(body)}");
                }

                // Finished / FinishedWithErrors : le rapport est disponible.
                if (root.TryGetProperty("resultFileUris", out var uris) && uris.GetArrayLength() > 0)
                {
                    return new Uri(uris[0].GetString()!);
                }

                throw new InvalidOperationException($"Checker finished ({status}) without a result file. {Trim(body)}");
            }

            if (response.StatusCode != HttpStatusCode.Accepted)
            {
                throw new InvalidOperationException($"Checker status returned {response.StatusCode}. {Trim(body)}");
            }

            await Task.Delay(TimeSpan.FromSeconds(15), cancellationToken);
        }

        throw new TimeoutException("Checker analysis did not finish within 15 minutes.");
    }

    private async Task<string> DownloadSarifAsync(Uri resultUri, CancellationToken cancellationToken)
    {
        // Le SAS URI est auto-porteur : pas d'en-tête d'autorisation.
        var zipBytes = await _http.GetByteArrayAsync(resultUri, cancellationToken);
        using var archive = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
        var entry = archive.Entries.FirstOrDefault(e => e.Name.EndsWith(".sarif", StringComparison.OrdinalIgnoreCase))
            ?? archive.Entries.FirstOrDefault(e => e.Name.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException("No SARIF file in the Checker result zip.");
        using var reader = new StreamReader(entry.Open());
        return await reader.ReadToEndAsync(cancellationToken);
    }

    private HttpRequestMessage Authorized(HttpMethod method, string url, string token, Guid correlationId)
    {
        var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        request.Headers.Add("x-ms-correlation-id", correlationId.ToString());
        // L'API attend l'ID du tenant de l'application (app registration) dans cet en-tête.
        request.Headers.Add("x-ms-tenant-id", _connection.TenantId!);
        request.Headers.Accept.ParseAdd("application/json");
        return request;
    }

    private static string Trim(string body) => body.Length <= 800 ? body : body[..800];

    private static int SeverityRank(string severity) => severity.ToLowerInvariant() switch
    {
        "critical" => 4,
        "high" => 3,
        "medium" => 2,
        "low" => 1,
        _ => 0,
    };
}
