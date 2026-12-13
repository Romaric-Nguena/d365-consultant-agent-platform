using System.ComponentModel;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

/// <summary>
/// La moitié du pipeline plugin qui exige <b>la machine</b> : branche de ticket, génération d'un
/// projet conforme, commits, compilation, tests unitaires.
///
/// <para><b>Pourquoi ces cinq tools vivent à part (ADR-016).</b> Ils ne dépendent que de
/// <see cref="IPluginPipeline"/>, donc du disque, de git et du SDK .NET — jamais de Dataverse. Le
/// reste du pipeline (déploiement, assembly, étapes) exige la passerelle Dataverse et le secret du
/// client, qui n'ont rien à faire sur un poste : c'est le partage « le poste compile, le serveur
/// déploie » (#36), et il devient ici un partage de <b>types</b>, pas seulement d'intention.</para>
///
/// <para>La conséquence pratique est que le runner mince peut n'enregistrer que cette classe. Sans
/// la séparation, <c>tools/list</c> annoncerait des tools qui tomberaient à l'appel — un mensonge
/// que le consultant ne découvrirait qu'au milieu d'un ticket.</para>
/// </summary>
[McpServerToolType]
public sealed class PluginBuildTools
{
    private readonly IPluginPipeline _pipeline;

    public PluginBuildTools(IPluginPipeline pipeline) => _pipeline = pipeline;

    [McpServerTool(Name = "create_plugin_branch")]
    [Description("Creates (or resets) the ticket branch code/<workItem> in the client's code repository working copy. The branch is named after the TICKET, never after what it was guessed to contain — it carries plug-in C# and JavaScript web resources alike (#133). Requires an approved plan (runId + planHash).")]
    public Task<PluginBranchResult> CreateBranchAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _pipeline.CreateBranchAsync(id, cancellationToken));
    }

    [McpServerTool(Name = "scaffold_plugin")]
    [Description("Scaffolds a business OBJECTIVE into the client's plugin project, following the client structure: one folder per table, one step class per message+stage (PostUpdate, PreDelete...), and one file per objective under Services/<table>/. The step class is DERIVED from message+stage — you never name it — and it is the type Dataverse registers (it implements IPlugin through StepBase/PluginBase). When the step class already exists, the objective is appended to its ordered list rather than creating a second step: ten objectives on one table after three years must stay ten files and ONE registration, not ten pipeline invocations ordered by an invisible rank. Nothing existing is ever overwritten. Requires an approved plan (runId + planHash).")]
    public Task<PluginScaffoldResult> ScaffoldAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Project folder, relative to the client's code repo (e.g. src/Acme.Plugins).")] string projectDirectory,
        [Description("Assembly name (e.g. Acme.Plugins).")] string assemblyName,
        [Description("Root namespace.")] string @namespace,
        [Description("Table the objective targets (logical name) — becomes its folder.")] string table,
        [Description("Message: Create, Update or Delete. With the stage, it determines the step class name.")] string message,
        [Description("Objective class name, in business terms (e.g. RecalculateReportTotal). NOT the step name — the step is derived.")] string objectiveName,
        [Description("Pipeline stage: PreValidation, PreOperation or PostOperation (default).")] string stage = "PostOperation",
        [Description("What the objective does — goes into its documentation.")] string? description = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _pipeline.ScaffoldAsync(id,
            new ScaffoldPluginInput(projectDirectory, assemblyName, @namespace, table, message, objectiveName, stage, description),
            cancellationToken));
    }

    [McpServerTool(Name = "scaffold_webresource")]
    [Description("Scaffolds a conforming JavaScript web resource in the client's source repository, under WebResources/Scripts/<table>/, following the client structure: one global namespace object per client, constants first, onLoad wiring the handlers. The FILE NAME follows the client naming convention (lowercase <prefix>_<table><kind>.js), not the casing found in legacy projects — upsert_webresource enforces that convention, so a file scaffolded otherwise would be refused at publication. Ribbon scripts are scaffolded WITHOUT any DOM manipulation: hiding a button through window.top/querySelector is unsupported by Microsoft and breaks on the next platform update. Never overwrites. Requires an approved plan (runId + planHash).")]
    public Task<WebResourceScaffoldResult> ScaffoldWebResourceAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Table the script targets (logical name).")] string table,
        [Description("Kind: form (OnLoad/OnSave) or ribbon (command bar actions and display rules).")] string kind,
        [Description("The client's global JS namespace object, e.g. Contoso. One per client.")] string @namespace,
        [Description("Client customization prefix, e.g. contoso.")] string prefix,
        [Description("What the script does — goes into its header comment.")] string? description = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _pipeline.ScaffoldWebResourceAsync(id,
            new ScaffoldWebResourceInput(table, kind, @namespace, prefix, description), cancellationToken));
    }

    [McpServerTool(Name = "commit_files")]
    [Description("Writes files into the client's source working copy and commits them in one batch, and can DELETE files in the same commit — which is what makes a refactor (renaming a class, moving a file) expressible through the tool at all. Deleting a path that is already gone is tolerated, so replaying a refactor ticket stays harmless. Refused: paths escaping the repository, anything under .git, deleting a directory, a path listed as both written and deleted, and a C# file containing a line longer than 500 characters — write real C#, with line breaks and indentation, not a class folded onto one line. The same anomaly in a .js/.json/.xml file is reported in formattingWarnings without blocking, since a minified web resource is legitimate. Requires an approved plan (runId + planHash).")]
    public Task<PluginCommitResult> CommitFilesAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Files to write (path relative to the repo + full content). May be empty when the commit only deletes.")] PluginFileInput[] files,
        [Description("Commit message (the ticket reference is appended).")] string message,
        [Description("Paths to delete, relative to the repo. Use it for the source side of a rename: write the target here in 'files', list the old path here.")] string[]? deletedPaths = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _pipeline.CommitFilesAsync(
            id, files.Select(f => new PluginFile(f.Path, f.Content)).ToList(), message,
            deletedPaths, cancellationToken));
    }

    [McpServerTool(Name = "patch_canvas_source")]
    [Description("Changes ONE property of ONE control in a canvas app's source file (.pa.yaml) in the client repository, then commits it. You never write the file — you designate a control and a property that ALREADY EXIST and supply a Power Fx formula; the server replaces that single line and leaves the rest of the file byte for byte identical, so the pull request diff is one line. REFUSED, each by name: a control that does not exist (the ones present are listed), a control name appearing twice, a property not written in the source (in this format an unwritten property is at its DEFAULT — adding it changes the structure, not a value), a formula not starting with '=', a multi-line formula, and any file containing a CODE COMPONENT (PCF), because editing such a file stops the app from running. Requires the client to have enabled Power Platform Git integration and to have PUBLISHED the app — otherwise the file is not in the repository at all, and that is a configuration matter, not a failure. Requires an approved plan (runId + planHash).")]
    public Task<CanvasSourcePatchResult> PatchCanvasSourceAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Path of the .pa.yaml file relative to the repo — it must sit under a 'Src' folder (e.g. canvas/MyApp/Src/Accueil.pa.yaml).")] string filePath,
        [Description("Name of the control, exactly as it appears in Power Apps Studio and in the file.")] string controlName,
        [Description("Name of the property to change — it must already be present in the file.")] string propertyName,
        [Description("The new Power Fx formula. It MUST start with '=' (e.g. =\"Bonjour\" or =RGBA(0,0,0,1)).")] string formula,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _pipeline.PatchCanvasSourceAsync(
            id, new CanvasSourcePatchInput(filePath, controlName, propertyName, formula), cancellationToken));
    }

    [McpServerTool(Name = "build_plugin")]
    [Description("Runs dotnet build (Release) on the plugin project. The full output is archived as an artifact; a failure returns the compiler errors. Requires an approved plan (runId + planHash).")]
    public Task<PluginBuildResult> BuildAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Path of the .csproj FILE, relative to the client's code repo (e.g. src/Acme.Plugins/Acme.Plugins.csproj) — not the project folder.")] string projectPath,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _pipeline.BuildAsync(id, projectPath, cancellationToken));
    }

    [McpServerTool(Name = "run_unit_tests")]
    [Description("Runs dotnet test on the plugin test project (FakeXrmEasy lives in the client repository). Output archived as an artifact. 'tests' reports how many tests actually ran (total/passed/failed/skipped) — read it rather than trusting 'succeeded' alone, and note that a null 'tests' means the count could not be read, never that no test ran. A run where zero tests executed is REFUSED: an empty test project exits 0, so reporting it as a success would claim green tests for coverage that does not exist. Requires an approved plan (runId + planHash).")]
    public Task<PluginBuildResult> RunTestsAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Path of the TEST .csproj FILE, relative to the client's code repo (e.g. tests/Acme.Plugins.Tests/Acme.Plugins.Tests.csproj) — not the project folder.")] string testProjectPath,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _pipeline.RunTestsAsync(id, testProjectPath, cancellationToken));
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
            or InvalidOperationException
            or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }
}
