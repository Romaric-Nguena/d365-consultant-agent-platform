using System.Text.Json;
using System.Text.RegularExpressions;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Dataverse;

public sealed partial class FixSolutionService : IFixSolutionService
{
    private const string InitialVersion = "1.0.0";

    [GeneratedRegex("^[a-z][a-z0-9_]{1,49}$")]
    private static partial Regex ValidSlug();

    private readonly IRunLifecycleService _runs;
    private readonly IRunRepository _runRepository;
    private readonly IClientProfileRepository _profiles;
    private readonly IDataverseGateway _dataverse;
    private readonly IActionLogStore _journal;
    private readonly IUsageRecorder _usage;

    public FixSolutionService(
        IRunLifecycleService runs,
        IRunRepository runRepository,
        IClientProfileRepository profiles,
        IDataverseGateway dataverse,
        IActionLogStore journal,
        IUsageRecorder usage)
    {
        _runs = runs;
        _runRepository = runRepository;
        _profiles = profiles;
        _dataverse = dataverse;
        _journal = journal;
        _usage = usage;
    }

    public async Task<FixSolutionResult> CreateFixSolutionAsync(
        Guid runId,
        string slug,
        string? publisherUniqueName = null,
        CancellationToken cancellationToken = default)
    {
        var run = await _runs.GetAsync(runId, cancellationToken)
            ?? throw new RunNotFoundException(runId);

        if (!string.IsNullOrWhiteSpace(run.FixSolutionUniqueName))
        {
            throw new InvalidOperationException(
                $"Run '{runId}' already has a FIX solution ('{run.FixSolutionUniqueName}'): one FIX per run.");
        }

        if (slug is null || !ValidSlug().IsMatch(slug))
        {
            throw new ArgumentException(
                $"'{slug}' is not a valid slug (expected: ^[a-z][a-z0-9_]{{1,49}}$, e.g. 'delai_relance').", nameof(slug));
        }

        try
        {
            var publisher = await ResolvePublisherAsync(publisherUniqueName, cancellationToken);
            var uniqueName = BuildUniqueName(publisher.Prefix, run.WorkItemId, slug);

            var solutionId = await _dataverse.CreateSolutionAsync(
                new DataverseSolutionSpec(
                    uniqueName,
                    $"FIX {run.WorkItemId} — {slug}",
                    publisher.Id,
                    Description(run),
                    InitialVersion),
                cancellationToken);

            run.FixSolutionUniqueName = uniqueName;
            await _runRepository.UpdateAsync(run, cancellationToken);

            await JournalAsync(run, ActionOutcome.Success,
                new { uniqueName, publisher = publisher.UniqueName, solutionId }, cancellationToken);
            await RecordUsageAsync(run, "success", cancellationToken);

            return new FixSolutionResult(solutionId, uniqueName, publisher.UniqueName, publisher.Prefix, InitialVersion);
        }
        catch (Exception ex) when (ex is PublisherNotAllowedException or ClientProfileMissingException)
        {
            await JournalAsync(run, ActionOutcome.Refused, new { reason = ex.Message, publisher = publisherUniqueName }, cancellationToken);
            await RecordUsageAsync(run, "refused", cancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            await ActionLogFailure.RecordAsync(_journal, _usage, run, "create_fix_solution", ex);
            throw;
        }
    }

    private async Task<DataversePublisher> ResolvePublisherAsync(string? requested, CancellationToken cancellationToken)
    {
        var profile = await _profiles.GetAsync(cancellationToken)
            ?? throw new ClientProfileMissingException("no client profile is configured for this tenant (admin console, F-401).");

        var allowed = ParseWhitelist(profile.AllowedPublishersJson);
        if (allowed.Count == 0)
        {
            throw new ClientProfileMissingException("the client profile has no publisher whitelist (invariant I8).");
        }

        var effective = requested ?? profile.DefaultPublisher
            ?? throw new ClientProfileMissingException("no publisher was requested and the profile has no default publisher.");

        if (!allowed.Contains(effective))
        {
            throw new PublisherNotAllowedException(
                effective, $"not in the client whitelist [{string.Join(", ", allowed)}].");
        }

        var publisher = (await _dataverse.ListPublishersAsync(cancellationToken))
            .FirstOrDefault(p => string.Equals(p.UniqueName, effective, StringComparison.OrdinalIgnoreCase))
            ?? throw new PublisherNotAllowedException(effective, "it does not exist in the target environment.");

        if (publisher.IsDataverseDefault)
        {
            throw new PublisherNotAllowedException(
                effective, "the Dataverse default publisher is forbidden (invariant I8).");
        }

        if (string.IsNullOrWhiteSpace(publisher.Prefix))
        {
            throw new PublisherNotAllowedException(effective, "it has no customization prefix.");
        }

        return publisher;
    }

    private static HashSet<string> ParseWhitelist(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            var names = JsonSerializer.Deserialize<string[]>(json) ?? [];
            return new HashSet<string>(names, StringComparer.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            throw new ClientProfileMissingException("the publisher whitelist of the profile is not a valid JSON array.");
        }
    }

    private static string BuildUniqueName(string prefix, string workItemId, string slug)
    {
        var safeWorkItem = new string(workItemId.Where(char.IsLetterOrDigit).ToArray());
        return $"FIX_{prefix.ToUpperInvariant()}_{safeWorkItem}_{slug}";
    }

    private static string Description(Run run) =>
        $"FIX container for work item {run.WorkItemId} (run {run.Id:D})." +
        (string.IsNullOrWhiteSpace(run.Summary) ? string.Empty : $" {run.Summary}");

    private Task JournalAsync(Run run, ActionOutcome outcome, object payload, CancellationToken cancellationToken)
    {
        return _journal.AppendAsync(new ActionLogEntry
        {
            RunId = run.Id,
            WorkItemId = run.WorkItemId,
            ToolName = "create_fix_solution",
            Outcome = outcome,
            PayloadJson = JsonSerializer.Serialize(payload),
        }, cancellationToken);
    }

    private Task RecordUsageAsync(Run run, string outcome, CancellationToken cancellationToken)
    {
        return _usage.RecordAsync(
            UsageKind.WriteToolCall,
            1,
            "call",
            run.Id,
            run.WorkItemId,
            $$"""{"tool":"create_fix_solution","outcome":"{{outcome}}"}""",
            cancellationToken);
    }
}
