using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Jobs;

namespace D365ConsultantAgent.Knowledge;

/// <summary>
/// Metadata snapshot pipeline (cadrage §7.3): extraction via the gateway, deterministic
/// normalized JSON (sorted, indented → exploitable Git diffs), archive zip as artifact,
/// optional Git commit under metadata/, knowledge base reload (replace).
/// </summary>
public sealed class MetadataSnapshotService : IMetadataSnapshotService
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };

    private readonly IDataverseGateway _dataverse;
    private readonly IKnowledgeStore _store;
    private readonly IArtifactStore _artifacts;
    private readonly IActionLogStore _journal;
    private readonly IUsageRecorder _usage;
    private readonly IGitSnapshotWriter _git;
    private readonly SnapshotOptions _options;
    private readonly TimeProvider _time;

    public MetadataSnapshotService(
        IDataverseGateway dataverse,
        IKnowledgeStore store,
        IArtifactStore artifacts,
        IActionLogStore journal,
        IUsageRecorder usage,
        IGitSnapshotWriter git,
        SnapshotOptions options,
        TimeProvider time)
    {
        _dataverse = dataverse;
        _store = store;
        _artifacts = artifacts;
        _journal = journal;
        _usage = usage;
        _git = git;
        _options = options;
        _time = time;
    }

    public async Task<MetadataSnapshotResult> RunSnapshotAsync(CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();

        var tables = await _dataverse.RetrieveAllTablesAsync(cancellationToken);
        var solutions = await _dataverse.ListSolutionsSnapshotAsync(cancellationToken);
        var forms = await _dataverse.ListFormsSnapshotAsync(cancellationToken);
        var views = await _dataverse.ListViewsSnapshotAsync(cancellationToken);
        var steps = await _dataverse.ListPluginStepsSnapshotAsync(cancellationToken);
        var flows = await _dataverse.ListFlowsSnapshotAsync(cancellationToken);
        var businessRules = await _dataverse.ListBusinessRulesSnapshotAsync(cancellationToken);

        var files = BuildNormalizedFiles(tables, solutions, forms, views, steps, flows, businessRules);

        // Archive first (source of truth), then Git, then knowledge reload.
        var artifactRef = await ArchiveAsync(files, cancellationToken);

        string? commitId = null;
        bool? gitChanged = null;
        if (!string.IsNullOrWhiteSpace(_options.RepoPath))
        {
            WriteFiles(_options.RepoPath!, files);
            var commit = await _git.CommitAsync(
                _options.RepoPath!, "metadata",
                $"Metadata snapshot ({tables.Count} tables)", cancellationToken);
            commitId = commit.CommitId;
            gitChanged = commit.Changed;
        }

        var records = BuildKnowledgeRecords(tables, solutions, forms, views, steps, flows, businessRules);
        var snapshot = await _store.ReplaceSnapshotAsync(
            records,
            ["table", "solution", "form", "view", "pluginstep", "flow", "businessrule"],
            cancellationToken);

        stopwatch.Stop();
        var result = new MetadataSnapshotResult(
            snapshot.Id, snapshot.ComponentCount, Math.Round(stopwatch.Elapsed.TotalSeconds, 1), artifactRef, commitId, gitChanged);

        await _journal.AppendAsync(new ActionLogEntry
        {
            RunId = Guid.Empty,
            WorkItemId = "system",
            ToolName = "run_metadata_snapshot",
            Outcome = ActionOutcome.Success,
            PayloadJson = JsonSerializer.Serialize(result),
        }, cancellationToken);
        await _usage.RecordAsync(
            UsageKind.JobMinutes, Math.Max(1, (decimal)Math.Ceiling(stopwatch.Elapsed.TotalMinutes)), "minute",
            null, "system", """{"tool":"run_metadata_snapshot"}""", cancellationToken);

        return result;
    }

    private static SortedDictionary<string, string> BuildNormalizedFiles(
        IReadOnlyList<MetadataTableSnapshot> tables,
        IReadOnlyList<MetadataSolutionSnapshot> solutions,
        IReadOnlyList<MetadataFormSnapshot> forms,
        IReadOnlyList<MetadataViewSnapshot> views,
        IReadOnlyList<MetadataPluginStepSnapshot> steps,
        IReadOnlyList<MetadataFlowSnapshot> flows,
        IReadOnlyList<MetadataBusinessRuleSnapshot> businessRules)
    {
        var files = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["metadata/solutions.json"] = JsonSerializer.Serialize(solutions, Json),
            ["metadata/pluginsteps.json"] = JsonSerializer.Serialize(steps, Json),
            ["metadata/flows.json"] = JsonSerializer.Serialize(flows, Json),
            ["metadata/businessrules.json"] = JsonSerializer.Serialize(businessRules, Json),
        };

        foreach (var table in tables)
        {
            files[$"metadata/tables/{table.LogicalName}.json"] = JsonSerializer.Serialize(table, Json);
        }

        foreach (var group in forms.GroupBy(f => f.TableLogicalName))
        {
            files[$"metadata/forms/{group.Key}.json"] = JsonSerializer.Serialize(group.ToList(), Json);
        }

        foreach (var group in views.GroupBy(v => v.TableLogicalName))
        {
            files[$"metadata/views/{group.Key}.json"] = JsonSerializer.Serialize(group.ToList(), Json);
        }

        return files;
    }

    private static IReadOnlyList<KnowledgeComponentRecord> BuildKnowledgeRecords(
        IReadOnlyList<MetadataTableSnapshot> tables,
        IReadOnlyList<MetadataSolutionSnapshot> solutions,
        IReadOnlyList<MetadataFormSnapshot> forms,
        IReadOnlyList<MetadataViewSnapshot> views,
        IReadOnlyList<MetadataPluginStepSnapshot> steps,
        IReadOnlyList<MetadataFlowSnapshot> flows,
        IReadOnlyList<MetadataBusinessRuleSnapshot> businessRules)
    {
        var records = new List<KnowledgeComponentRecord>();
        records.AddRange(tables.Select(t => new KnowledgeComponentRecord(
            "table", t.LogicalName, t.DisplayName, null, JsonSerializer.Serialize(t, Json))));
        records.AddRange(solutions.Select(s => new KnowledgeComponentRecord(
            "solution", s.UniqueName, s.FriendlyName, null, JsonSerializer.Serialize(s, Json))));
        records.AddRange(forms.Select(f => new KnowledgeComponentRecord(
            "form", f.Name, f.Name, f.TableLogicalName, JsonSerializer.Serialize(f, Json))));
        records.AddRange(views.Select(v => new KnowledgeComponentRecord(
            "view", v.Name, v.Name, v.TableLogicalName, JsonSerializer.Serialize(v, Json))));
        records.AddRange(steps.Select(p => new KnowledgeComponentRecord(
            "pluginstep", p.Name, p.Name, p.TableLogicalName, JsonSerializer.Serialize(p, Json))));
        records.AddRange(flows.Select(f => new KnowledgeComponentRecord(
            "flow", f.Name, f.Name, f.PrimaryTable, JsonSerializer.Serialize(f, Json))));
        // Type PROPRE, jamais fondu dans « flow » : tout l'interet est qu'un agent puisse conclure
        // « la cause est une regle metier » plutot que « quelque chose dans workflow ». La logique
        // part dans la charge utile, que l'index couvre en texte integral — c'est ce qui rend
        // « quelles regles metier touchent cette colonne » repondable.
        records.AddRange(businessRules.Select(r => new KnowledgeComponentRecord(
            "businessrule", r.Name, r.Name, r.PrimaryTable, JsonSerializer.Serialize(r, Json))));
        return records;
    }

    private async Task<string> ArchiveAsync(SortedDictionary<string, string> files, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        using (var archive = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach (var (path, content) in files)
            {
                var entry = archive.CreateEntry(path, CompressionLevel.Optimal);
                await using var stream = entry.Open();
                await stream.WriteAsync(Encoding.UTF8.GetBytes(content), cancellationToken);
            }
        }

        buffer.Position = 0;
        return await _artifacts.SaveAsync(
            new ArtifactLocation("metadata", Guid.Empty, $"snapshot-{_time.GetUtcNow().UtcDateTime:yyyyMMddHHmmss}.zip"),
            buffer,
            "application/zip",
            cancellationToken);
    }

    private static void WriteFiles(string repoPath, SortedDictionary<string, string> files)
    {
        var metadataRoot = Path.Combine(repoPath, "metadata");
        if (Directory.Exists(metadataRoot))
        {
            Directory.Delete(metadataRoot, recursive: true);
        }

        foreach (var (relativePath, content) in files)
        {
            var fullPath = Path.Combine(repoPath, relativePath.Replace('/', Path.DirectorySeparatorChar));
            Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
            File.WriteAllText(fullPath, content);
        }
    }
}
