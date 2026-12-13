using System.Text.Json;
using System.Text.RegularExpressions;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Dataverse;

public sealed class WebResourceService : IWebResourceService
{
    private readonly IRunLifecycleService _runs;
    private readonly IClientProfileRepository _profiles;
    private readonly IDataverseGateway _dataverse;
    private readonly IActionLogStore _journal;
    private readonly IUsageRecorder _usage;

    private readonly EsnProfileOptions _esn;

    public WebResourceService(
        IRunLifecycleService runs,
        IClientProfileRepository profiles,
        IDataverseGateway dataverse,
        IActionLogStore journal,
        IUsageRecorder usage,
        EsnProfileOptions? esn = null)
    {
        _runs = runs;
        _profiles = profiles;
        _dataverse = dataverse;
        _journal = journal;
        _usage = usage;
        _esn = esn ?? new EsnProfileOptions();
    }

    public async Task<WebResourceOperationResult> UpsertAsync(
        Guid runId, UpsertWebResourceInput input, CancellationToken cancellationToken = default)
    {
        var (run, fix) = await ResolveAsync(runId, cancellationToken);
        ArgumentException.ThrowIfNullOrWhiteSpace(input.JavaScript);

        try
        {
            await EnsureNamingConventionAsync(input.Name, fix, cancellationToken);

            // Coded lint (F-204c): Microsoft-unsupported patterns refused before any write.
            var violations = WebResourceLint.Analyze(input.JavaScript);
            if (violations.Count > 0)
            {
                throw new WebResourceLintException(input.Name, violations);
            }
        }
        catch (Exception ex) when (ex is NamingConventionViolationException or WebResourceLintException)
        {
            // Blocking warning (cadrage §8.2): journaled and billed, nothing written.
            await JournalAsync(run, "upsert_webresource", ActionOutcome.Refused, new { reason = ex.Message }, cancellationToken);
            await RecordUsageAsync(run, "upsert_webresource", "refused", cancellationToken);
            throw;
        }

        try
        {
            var upsert = await _dataverse.UpsertWebResourceAsync(
                new DataverseWebResourceSpec(input.Name, input.DisplayName, input.Description, input.JavaScript),
                cancellationToken);

            await _dataverse.AddSolutionComponentAsync(fix, 61, upsert.Id, false, false, cancellationToken);

            var result = new WebResourceOperationResult("upsert_webresource", fix, upsert.Id, input.Name, upsert.Created);
            await JournalAsync(run, "upsert_webresource", ActionOutcome.Success, result, cancellationToken);
            await RecordUsageAsync(run, "upsert_webresource", "success", cancellationToken);
            return result;
        }
        catch (Exception ex)
        {
            await ActionLogFailure.RecordAsync(_journal, _usage, run, "upsert_webresource", ex);
            throw;
        }
    }

    public async Task<WebResourceOperationResult> PublishAsync(
        Guid runId, string name, CancellationToken cancellationToken = default)
    {
        var (run, fix) = await ResolveAsync(runId, cancellationToken);

        try
        {
            var webResource = await _dataverse.GetWebResourceAsync(name, cancellationToken: cancellationToken)
                ?? throw new InvalidOperationException($"Web resource '{name}' does not exist: upsert it first.");

            await _dataverse.PublishWebResourceAsync(webResource.Id, cancellationToken);

            var result = new WebResourceOperationResult("publish_webresource", fix, webResource.Id, name, false);
            await JournalAsync(run, "publish_webresource", ActionOutcome.Success, result, cancellationToken);
            await RecordUsageAsync(run, "publish_webresource", "success", cancellationToken);
            return result;
        }
        catch (Exception ex)
        {
            await ActionLogFailure.RecordAsync(_journal, _usage, run, "publish_webresource", ex);
            throw;
        }
    }

    public async Task<WebResourceContent?> ReadAsync(string name, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var webResource = await _dataverse.GetWebResourceAsync(name, includeContent: true, cancellationToken);
        return webResource is null
            ? null
            : new WebResourceContent(
                webResource.Name,
                webResource.Id,
                webResource.IsManaged,
                webResource.JavaScript,
                webResource.JavaScript?.Length ?? 0);
    }

    private async Task EnsureNamingConventionAsync(string name, string fix, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new NamingConventionViolationException(name ?? string.Empty, "the name is empty.");
        }

        // Client-profile convention first (cadrage §8.2), ESN defaults next (#12),
        // publisher prefix + .js as the coded fallback.
        var profile = await _profiles.GetAsync(cancellationToken);
        var pattern = ReadWebResourcePattern(profile?.NamingConventionsJson)
            ?? ReadWebResourcePattern(_esn.NamingConventionsJson);
        if (pattern is not null)
        {
            if (!Regex.IsMatch(name, pattern, RegexOptions.None, TimeSpan.FromSeconds(1)))
            {
                throw new NamingConventionViolationException(
                    name, $"it does not match the client web resource naming convention '{pattern}'.");
            }

            return;
        }

        var publisher = await _dataverse.GetSolutionPublisherAsync(fix, cancellationToken);
        var prefix = publisher.Prefix.ToLowerInvariant();
        if (!name.StartsWith($"{prefix}_", StringComparison.OrdinalIgnoreCase))
        {
            throw new NamingConventionViolationException(
                name, $"it must start with the publisher prefix '{prefix}_' of the run's FIX solution.");
        }

        // Default JS convention (F-204b, docs/ARCHITECTURE.md): lowercase
        // name ending in .js — a client-profile webResourceNameRegex replaces this entirely.
        if (!Regex.IsMatch(name, $"^{Regex.Escape(prefix)}_[a-z0-9._/]+\\.js$", RegexOptions.None, TimeSpan.FromSeconds(1)))
        {
            throw new NamingConventionViolationException(
                name, $"it must be lowercase and end in '.js' ({prefix}_<table><component>.js — reference: docs/ARCHITECTURE.md).");
        }
    }

    private static string? ReadWebResourcePattern(string? namingConventionsJson)
    {
        if (string.IsNullOrWhiteSpace(namingConventionsJson))
        {
            return null;
        }

        try
        {
            using var document = JsonDocument.Parse(namingConventionsJson);
            return document.RootElement.TryGetProperty("webResourceNameRegex", out var value)
                && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;
        }
        catch (JsonException)
        {
            throw new ClientProfileMissingException("the naming conventions of the profile are not valid JSON.");
        }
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

    private Task RecordUsageAsync(Run run, string toolName, string outcome, CancellationToken cancellationToken)
    {
        return _usage.RecordAsync(
            UsageKind.WriteToolCall, 1, "call", run.Id, run.WorkItemId,
            $$"""{"tool":"{{toolName}}","outcome":"{{outcome}}"}""",
            cancellationToken);
    }
}
