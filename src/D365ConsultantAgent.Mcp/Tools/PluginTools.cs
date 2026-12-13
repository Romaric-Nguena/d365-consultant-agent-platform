using System.ComponentModel;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

/// <summary>
/// Plugin pipeline tools (F-502, behind the central I2 gate): ticket branch, scaffolding from
/// the conforming templates, commits, build, unit tests and step registration. The templates
/// carry the Microsoft rules (SDK-style net462, plugin package — never ILMerge, business logic
/// in a Services layer) and register_step refuses an Update step without filtering attributes.
/// </summary>
[McpServerToolType]
public sealed class PluginTools
{
    private readonly IPluginRegistrationService _registration;
    private readonly IPluginDeployer _deployer;
    private readonly IDataverseGateway _dataverse;

    public PluginTools(
        IPluginRegistrationService registration,
        IPluginDeployer deployer,
        IDataverseGateway dataverse)
    {
        _registration = registration;
        _deployer = deployer;
        _dataverse = dataverse;
    }

    [McpServerTool(Name = "list_plugin_registrations")]
    [Description("Lists the plugin assemblies of the environment with their types and registered steps (message, table, stage, mode, enabled/disabled, filtering attributes, and the images each step carries). Read-only. Managed (Microsoft/ISV) assemblies are excluded unless includeManaged is set. Call this before changing an existing plugin: modifying an Update step requires knowing its current filtering attributes, and a Delete step is only meaningful if you know what its PreImage carries.")]
    public async Task<IReadOnlyList<DataversePluginRegistration>> ListPluginRegistrationsAsync(
        [Description("Filter on the assembly name (partial match). Omit for all of the client's assemblies.")] string? assemblyName = null,
        [Description("Filter on the table a step targets (logical name, e.g. account). Omit for all tables.")] string? tableLogicalName = null,
        [Description("Include managed assemblies (Microsoft/ISV). Off by default: an environment carries hundreds of them.")] bool includeManaged = false,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await _dataverse.ListPluginRegistrationsAsync(assemblyName, tableLogicalName, includeManaged, cancellationToken);
        }
        catch (DataverseGatewayException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "read_plugin_traces")]
    [Description("Reads the environment's plug-in trace log: the exception stack and the lines the plugin itself traced. Read-only. This is the only tool that shows an EXECUTION — list_plugin_registrations shows what is registered, search_code_index shows the source, neither says why a run failed. Errors only by default, most recent first. IMPORTANT: read 'setting' and 'diagnostic' before concluding. Plug-in trace logging is OFF by default in Dataverse, so an empty list can mean 'nothing was ever logged' rather than 'nothing failed' — the response says which. Traces are deleted by the platform after 24 hours.")]
    public async Task<DataversePluginTraceReport> ReadPluginTracesAsync(
        [Description("Filter on the plugin type name (partial match, e.g. ExpenseLineTotal). Omit for all types.")] string? typeName = null,
        [Description("Filter on the message (Create, Update, Delete...). Omit for all messages.")] string? messageName = null,
        [Description("Filter on the table the plugin ran against (logical name). Omit for all tables.")] string? tableLogicalName = null,
        [Description("Correlation id, to gather every trace of one and the same operation.")] string? correlationId = null,
        [Description("Errors only (default). Set to false to also see successful executions — only useful when the environment logs 'All'.")] bool onlyErrors = true,
        [Description("Time window in minutes (default 60, capped at 1440 — the platform keeps traces 24 hours).")] int sinceMinutes = 60,
        [Description("Max traces (default 20, cap 100).")] int maxResults = 20,
        CancellationToken cancellationToken = default)
    {
        Guid? correlation = null;
        if (!string.IsNullOrWhiteSpace(correlationId))
        {
            // Un identifiant illisible est refusé plutôt qu'ignoré : filtrer sur autre chose que ce
            // qui a été demandé rendrait des traces étrangères à l'opération étudiée.
            if (!Guid.TryParse(correlationId, out var parsed))
            {
                throw new McpException($"correlationId '{correlationId}' is not a GUID.");
            }

            correlation = parsed;
        }

        try
        {
            return await _dataverse.ReadPluginTracesAsync(
                new PluginTraceQuery(typeName, messageName, tableLogicalName, correlation, onlyErrors, sinceMinutes, maxResults),
                cancellationToken);
        }
        catch (DataverseGatewayException ex)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "deploy_plugin")]
    [Description("Builds the plugin project in Release and registers the assembly with its plugin types in the environment (sandbox isolation, database source — dependencies ship as plugin packages, never merged). Requires an approved plan (runId + planHash).")]
    public Task<PluginDeployResult> DeployAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Path of the .csproj FILE, relative to the plugins repo (e.g. src/Acme.Plugins/Acme.Plugins.csproj) — not the project folder.")] string projectPath,
        [Description("Plugin type names to register (namespace.Class), as scaffolded.")] string[] pluginTypeNames,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _deployer.DeployAsync(id, projectPath, pluginTypeNames, cancellationToken));
    }

    [McpServerTool(Name = "upsert_plugin_assembly")]
    [Description("Registers an ALREADY BUILT plugin read from the artifact store: a plugin package (with its dependencies) or a bare assembly, recognised by content. Unlike deploy_plugin it compiles nothing, so it needs no .NET SDK and no working copy — build where the SDK is (a consultant's machine, a pipeline), register from here. READ 'schemaWarning' in the result: the assembly's string literals are confronted with this environment's metadata index, and a logical name the environment does not know is named there. It does not block — the component may be created later in the ticket — but a plugin written for ANOTHER environment deploys without any error and fails on its first execution, in front of the end user. Requires an approved plan (runId + planHash).")]
    public async Task<PluginDeployResult> UpsertPluginAssemblyAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Artifact reference of the built plugin (.nupkg package or .dll assembly).")] string artifactRef,
        [Description("Plugin type names to register (namespace.Class).")] string[] pluginTypeNames,
        CancellationToken cancellationToken = default)
    {
        if (!Guid.TryParse(runId, out var id))
        {
            throw new McpException($"'{runId}' is not a valid run id (GUID expected).");
        }

        try
        {
            return await _deployer.RegisterFromArtifactAsync(id, artifactRef, pluginTypeNames, cancellationToken);
        }
        catch (Exception ex) when (ex is RunNotFoundException
            or PluginPipelineException
            or DataverseGatewayException
            or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "register_step")]
    [Description("Registers an SDK message processing step for a deployed plugin type and adds it to the run's FIX. An Update step MUST declare its filtering attributes (coded rule) and they must exist on the table. Use 'images' to attach a PreImage or PostImage — the snapshot of the row before or after the operation, read by the plugin under its alias. A PreImage is REQUIRED to do anything useful on Delete: the row is gone when the plugin runs, so its lookups and values are only reachable through the image. Impossible combinations are refused with the reason (PreImage on Create, PostImage on Delete, PostImage outside PostOperation, any image in PreValidation) rather than registered into an image that silently comes back empty. Requires an approved plan (runId + planHash).")]
    public Task<PluginStepResult> RegisterStepAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Full plugin type name (namespace.Class) as deployed.")] string pluginTypeName,
        [Description("Message: Create, Update, Delete, Associate...")] string message,
        [Description("Table logical name.")] string table,
        [Description("Columns that trigger the step — REQUIRED for Update.")] string[]? filteringAttributes = null,
        [Description("Stage: PreValidation, PreOperation or PostOperation (default).")] string stage = "PostOperation",
        [Description("Mode: Synchronous (default) or Asynchronous.")] string mode = "Synchronous",
        [Description("Step name. Defaults to '<type>: <message> of <table>'.")] string? stepName = null,
        [Description("Images to attach: PreImage or PostImage snapshots of the row.")] StepImageArg[]? images = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _registration.RegisterStepAsync(id,
            new RegisterStepInput(
                pluginTypeName, message, table, stage, mode, filteringAttributes, stepName,
                images?.Select(i => new StepImageInput(i.Alias, i.Type ?? "PreImage", i.Attributes)).ToList()),
            cancellationToken));
    }

    [McpServerTool(Name = "disable_step")]
    [Description("Disables (or re-enables) an existing plugin step by name and carries the state into the run's FIX. The step keeps existing — use it to switch a step off safely during an update. A missing step is refused. Requires an approved plan (runId + planHash).")]
    public Task<PluginStepChangeResult> DisableStepAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Exact name of the step to change.")] string stepName,
        [Description("true to disable (default), false to re-enable.")] bool disable = true,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _registration.DisableStepAsync(id, stepName, disable, cancellationToken));
    }

    [McpServerTool(Name = "remove_step")]
    [Description("Removes an existing plugin step by name from the environment. A missing step is refused. Note: deletion does not propagate through an unmanaged solution — prefer disable_step to switch a step off for a delivery. Requires an approved plan (runId + planHash).")]
    public Task<PluginStepChangeResult> RemoveStepAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Exact name of the step to remove.")] string stepName,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _registration.RemoveStepAsync(id, stepName, cancellationToken));
    }

    private static async Task<T> ExecuteAsync<T>(string runId, Func<Guid, Task<T>> operation)
    {
        if (!Guid.TryParse(runId, out var id))
        {
            throw new McpException($"'{runId}' is not a valid run id (GUID expected).");
        }

        try
        {
            return await operation(id);
        }
        catch (Exception ex) when (ex is RunNotFoundException
            or PluginPipelineException
            or DataverseGatewayException
            or InvalidOperationException
            or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }
}

/// <summary>One file to write in the plugins repository.</summary>
/// <summary>
/// Une image demandée à l'enregistrement d'un step, telle qu'elle arrive du protocole.
///
/// <para>Type dédié plutôt que <c>StepImageInput</c> du domaine : la couche outil décrit le
/// <b>contrat de surface</b> — champs simples, tableau natif, descriptions visibles par l'agent —
/// là où le domaine porte les valeurs par défaut et la sémantique.</para>
/// </summary>
public sealed record StepImageArg(
    [property: Description("Name the plugin reads the image under (context.PreEntityImages[\"...\"]).")] string Alias,
    [property: Description("PreImage (before the operation) or PostImage (after). PreImage is what a Delete needs.")] string? Type,
    [property: Description("Columns to carry. Omit for all of them — naming them is cheaper and says what the plugin actually uses.")] string[]? Attributes);

public sealed record PluginFileInput(
    [property: Description("Path relative to the plugins repository root.")] string Path,
    [property: Description("Full file content.")] string Content);
