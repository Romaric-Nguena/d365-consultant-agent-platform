using System.Text.Json;
using System.Text.RegularExpressions;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Dataverse;

public sealed partial class SchemaService : ISchemaService
{
    [GeneratedRegex("^[A-Za-z][A-Za-z0-9_]{0,99}$")]
    private static partial Regex ValidSchemaName();

    private readonly IRunLifecycleService _runs;
    private readonly IDataverseGateway _dataverse;
    private readonly IActionLogStore _journal;
    private readonly IUsageRecorder _usage;
    private readonly IClientProfileRepository _profiles;

    private readonly EsnProfileOptions _esn;

    public SchemaService(
        IRunLifecycleService runs,
        IDataverseGateway dataverse,
        IActionLogStore journal,
        IUsageRecorder usage,
        IClientProfileRepository profiles,
        EsnProfileOptions? esn = null)
    {
        _runs = runs;
        _dataverse = dataverse;
        _journal = journal;
        _usage = usage;
        _profiles = profiles;
        _esn = esn ?? new EsnProfileOptions();
    }

    /// <summary>
    /// Naming conventions of the tenant, layered (F-204b + #12): product defaults ← ESN
    /// defaults (Esn section) ← client profile overrides.
    /// </summary>
    private async Task<NamingConventions> ConventionsAsync(CancellationToken cancellationToken)
    {
        var profile = await _profiles.GetAsync(cancellationToken);
        return NamingConventions.FromLayers(_esn.NamingConventionsJson, profile?.NamingConventionsJson);
    }

    public Task<SchemaOperationResult> CreateTableAsync(
        Guid runId, CreateTableInput input, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, "create_table", async (run, fix, prefix, ct) =>
        {
            ValidatePrefixed(input.SchemaName, prefix);
            var primaryName = input.PrimaryNameSchemaName ?? $"{prefix}_name";
            ValidatePrefixed(primaryName, prefix);
            var conventions = await ConventionsAsync(ct);
            conventions.Validate("table", input.SchemaName, prefix);
            conventions.Validate("text", primaryName, prefix);

            var ownership = (input.Ownership ?? SchemaTableOwnership.UserOrTeam).ToLowerInvariant();
            if (!SchemaTableOwnership.Supported.Contains(ownership))
            {
                throw new ArgumentException(
                    $"Unsupported ownership '{input.Ownership}'. Supported: {string.Join(", ", SchemaTableOwnership.Supported)}.");
            }

            var creation = await _dataverse.CreateTableAsync(
                new DataverseTableSpec(
                    input.SchemaName,
                    input.DisplayName,
                    input.PluralDisplayName ?? $"{input.DisplayName}s",
                    input.Description,
                    primaryName,
                    input.PrimaryNameDisplayName ?? "Name",
                    ownership),
                ct);

            // A table CREATED by the run joins the FIX complete (subcomponents included):
            // everything under this root was just created by the ticket, and the platform
            // reports a segmented new table as depending on its Active layer — such a FIX
            // would not import on a target environment. Strict segmentation (I4) applies to
            // EXISTING tables (create_column, update_*, add_component_segmented).
            await _dataverse.AddSolutionComponentAsync(fix, 1, creation.EntityMetadataId, false, false, ct);

            return new SchemaOperationResult(
                "create_table", fix, input.SchemaName, creation.EntityMetadataId,
                [$"table:{input.SchemaName}"]);
        }, cancellationToken);
    }

    public Task<SchemaOperationResult> CreateColumnAsync(
        Guid runId, CreateColumnInput input, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, "create_column", async (run, fix, prefix, ct) =>
        {
            ValidatePrefixed(input.SchemaName, prefix);
            if (!SchemaColumnTypes.Supported.Contains(input.Type.ToLowerInvariant()))
            {
                throw new ArgumentException(
                    $"Unsupported column type '{input.Type}'. Supported: {string.Join(", ", SchemaColumnTypes.Supported)}.");
            }

            (await ConventionsAsync(ct)).Validate(input.Type.ToLowerInvariant(), input.SchemaName, prefix);

            var attributeId = await _dataverse.CreateColumnAsync(
                new DataverseColumnSpec(
                    input.TableLogicalName.ToLowerInvariant(),
                    input.SchemaName,
                    input.DisplayName,
                    input.Type,
                    input.Description,
                    input.Required,
                    input.MaxLength,
                    input.GlobalOptionSetName),
                ct);

            await _dataverse.AddSolutionComponentAsync(fix, 2, attributeId, false, false, ct);

            return new SchemaOperationResult(
                "create_column", fix, input.SchemaName, attributeId, [$"column:{input.SchemaName}"]);
        }, cancellationToken);
    }

    public Task<SchemaOperationResult> CreateRelationshipAsync(
        Guid runId, CreateRelationshipInput input, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, "create_relationship", async (run, fix, prefix, ct) =>
        {
            ValidatePrefixed(input.LookupSchemaName, prefix);
            (await ConventionsAsync(ct)).Validate("lookup", input.LookupSchemaName, prefix);

            // Documented motif [prefix]_[parent]_1toN_[child]_[key]: generated server-side
            // when omitted; a provided name must match it exactly.
            var conformingName = NamingConventions.BuildRelationshipName(
                prefix, input.ReferencedTable.ToLowerInvariant(), input.ReferencingTable.ToLowerInvariant(), input.LookupSchemaName.ToLowerInvariant());
            var schemaName = input.SchemaName ?? conformingName;
            ValidatePrefixed(schemaName, prefix);
            if (!string.Equals(schemaName, conformingName, StringComparison.OrdinalIgnoreCase))
            {
                throw new NamingViolationException(schemaName, "relationship", $"'{conformingName}'");
            }

            var creation = await _dataverse.CreateOneToManyRelationshipAsync(
                new DataverseRelationshipSpec(
                    schemaName,
                    input.ReferencedTable.ToLowerInvariant(),
                    input.ReferencingTable.ToLowerInvariant(),
                    input.LookupSchemaName,
                    input.LookupDisplayName),
                ct);

            await _dataverse.AddSolutionComponentAsync(fix, 10, creation.RelationshipMetadataId, false, false, ct);
            await _dataverse.AddSolutionComponentAsync(fix, 2, creation.LookupAttributeMetadataId, false, false, ct);

            return new SchemaOperationResult(
                "create_relationship", fix, schemaName, creation.RelationshipMetadataId,
                [$"relationship:{schemaName}", $"column:{input.LookupSchemaName}"]);
        }, cancellationToken);
    }

    public Task<SchemaOperationResult> CreateOptionSetAsync(
        Guid runId, CreateOptionSetInput input, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, "create_optionset", async (run, fix, prefix, ct) =>
        {
            ValidatePrefixed(input.Name, prefix);
            (await ConventionsAsync(ct)).Validate("optionset", input.Name, prefix);
            if (input.Options.Count == 0)
            {
                throw new ArgumentException("An option set needs at least one option.");
            }

            var optionSetId = await _dataverse.CreateGlobalOptionSetAsync(
                new DataverseOptionSetSpec(input.Name.ToLowerInvariant(), input.DisplayName, input.Options), ct);

            await _dataverse.AddSolutionComponentAsync(fix, 9, optionSetId, false, false, ct);

            return new SchemaOperationResult(
                "create_optionset", fix, input.Name, optionSetId, [$"optionset:{input.Name}"]);
        }, cancellationToken);
    }

    public Task<SchemaOperationResult> UpdateTableAsync(
        Guid runId, UpdateTableInput input, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, "update_table", async (run, fix, prefix, ct) =>
        {
            if (input.DisplayName is null && input.PluralDisplayName is null && input.Description is null)
            {
                throw new ArgumentException("update_table: provide at least one change (displayName, pluralDisplayName or description).");
            }

            var metadataId = await _dataverse.UpdateTableAsync(
                new DataverseTableUpdateSpec(
                    input.TableLogicalName.ToLowerInvariant(),
                    input.DisplayName,
                    input.PluralDisplayName,
                    input.Description),
                ct);

            await _dataverse.AddSolutionComponentAsync(fix, 1, metadataId, false, true, ct);

            return new SchemaOperationResult(
                "update_table", fix, input.TableLogicalName.ToLowerInvariant(), metadataId,
                [$"table:{input.TableLogicalName.ToLowerInvariant()}"]);
        }, cancellationToken);
    }

    public Task<SchemaOperationResult> UpdateColumnAsync(
        Guid runId, UpdateColumnInput input, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, "update_column", async (run, fix, prefix, ct) =>
        {
            if (input.DisplayName is null && input.Description is null && input.MaxLength is null)
            {
                throw new ArgumentException("update_column: provide at least one change (displayName, description or maxLength).");
            }

            var metadataId = await _dataverse.UpdateColumnAsync(
                new DataverseColumnUpdateSpec(
                    input.TableLogicalName.ToLowerInvariant(),
                    input.ColumnLogicalName.ToLowerInvariant(),
                    input.DisplayName,
                    input.Description,
                    input.MaxLength),
                ct);

            await _dataverse.AddSolutionComponentAsync(fix, 2, metadataId, false, false, ct);

            return new SchemaOperationResult(
                "update_column", fix, input.ColumnLogicalName.ToLowerInvariant(), metadataId,
                [$"column:{input.ColumnLogicalName.ToLowerInvariant()}"]);
        }, cancellationToken);
    }

    public Task<SchemaOperationResult> UpdateOptionSetAsync(
        Guid runId, UpdateOptionSetInput input, CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, "update_optionset", async (run, fix, prefix, ct) =>
        {
            var adds = input.AddOptions ?? [];
            var hasRelabel = input.RelabelValue is not null || input.RelabelLabel is not null;
            if (adds.Count == 0 && !hasRelabel)
            {
                throw new ArgumentException("update_optionset: provide options to add and/or a relabel (value + label).");
            }

            if (hasRelabel && (input.RelabelValue is null || string.IsNullOrWhiteSpace(input.RelabelLabel)))
            {
                throw new ArgumentException("update_optionset: a relabel needs both relabelValue and relabelLabel.");
            }

            var metadataId = await _dataverse.UpdateGlobalOptionSetAsync(
                new DataverseOptionSetUpdateSpec(
                    input.Name.ToLowerInvariant(), adds, input.RelabelValue, input.RelabelLabel),
                ct);

            await _dataverse.AddSolutionComponentAsync(fix, 9, metadataId, false, false, ct);

            return new SchemaOperationResult(
                "update_optionset", fix, input.Name.ToLowerInvariant(), metadataId,
                [$"optionset:{input.Name.ToLowerInvariant()}"]);
        }, cancellationToken);
    }

    private async Task<SchemaOperationResult> ExecuteAsync(
        Guid runId,
        string toolName,
        Func<Run, string, string, CancellationToken, Task<SchemaOperationResult>> operation,
        CancellationToken cancellationToken)
    {
        var run = await _runs.GetAsync(runId, cancellationToken)
            ?? throw new RunNotFoundException(runId);
        if (string.IsNullOrWhiteSpace(run.FixSolutionUniqueName))
        {
            throw new InvalidOperationException($"Run '{runId}' has no FIX solution yet: call create_fix_solution first.");
        }

        var fix = run.FixSolutionUniqueName;
        var publisher = await _dataverse.GetSolutionPublisherAsync(fix, cancellationToken);
        var prefix = publisher.Prefix.ToLowerInvariant();

        try
        {
            var result = await operation(run, fix, prefix, cancellationToken);

            await JournalAsync(run, toolName, ActionOutcome.Success, result, cancellationToken);
            await RecordUsageAsync(run, toolName, "success", cancellationToken);
            return result;
        }
        catch (Exception ex) when (ex is PrefixViolationException or NamingViolationException)
        {
            // Coded refusals (prefix I8, naming conventions F-204b) are audited and billed
            // like any write call (I5 + §10.3) — caught by the F-403 exactness criterion.
            await JournalAsync(run, toolName, ActionOutcome.Refused, new { reason = ex.Message }, cancellationToken);
            await RecordUsageAsync(run, toolName, "refused", cancellationToken);
            throw;
        }
        catch (Exception ex)
        {
            await ActionLogFailure.RecordAsync(_journal, _usage, run, toolName, ex);
            throw;
        }
    }

    private static void ValidatePrefixed(string schemaName, string prefix)
    {
        if (string.IsNullOrWhiteSpace(schemaName) || !ValidSchemaName().IsMatch(schemaName))
        {
            throw new ArgumentException(
                $"'{schemaName}' is not a valid schema name (expected: letters/digits/underscore, 1-100 chars).");
        }

        if (!schemaName.StartsWith($"{prefix}_", StringComparison.OrdinalIgnoreCase))
        {
            throw new PrefixViolationException(schemaName, prefix);
        }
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
