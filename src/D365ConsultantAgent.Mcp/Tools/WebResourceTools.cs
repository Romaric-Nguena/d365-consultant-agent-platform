using System.ComponentModel;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

/// <summary>
/// JavaScript web resource tools (behind the central I2 gate). The client profile naming
/// convention is enforced server-side as a blocking warning.
/// </summary>
[McpServerToolType]
public sealed class WebResourceTools
{
    private readonly IWebResourceService _webResources;
    private readonly ISourceRepoProvider _sources;

    public WebResourceTools(IWebResourceService webResources, ISourceRepoProvider? sources = null)
    {
        _webResources = webResources;
        _sources = sources ?? new NoSourceRepos();
    }

    /// <summary>
    /// Le code deploye est-il aussi versionne ? (#92)
    ///
    /// <para>Sur un poste consultant, le parcours complet est `scaffold_webresource` -> `commit_files`
    /// -> `upsert_webresource` : le JavaScript vit alors dans le depot du client ET dans Dataverse.
    /// Appele seul — depuis Claude, Copilot Studio, ou l'heberge — l'upsert ne met le code que dans
    /// Dataverse. Le run se termine au vert, et personne ne sait que le source n'existe nulle part.</para>
    ///
    /// <para>On ne bloque pas : deployer sans versionner reste parfois le bon choix (correctif
    /// urgent, environnement sans depot). On le <b>dit</b>, ce qui est la difference entre un
    /// compromis assume et un oubli.</para>
    /// </summary>
    private string? SourceWarning() =>
        _sources.GetSourceRepos().Count == 0
            ? null
            : "This JavaScript is deployed to Dataverse but is NOT under source control in the "
              + "client's repository: no review, no history, no diff at the next ticket. To version "
              + "it, go through the local runner (scaffold_webresource then commit_files) before the "
              + "upsert. If this is a deliberate trade-off, say so in the delivery report.";

    [McpServerTool(Name = "upsert_webresource")]
    [Description("Creates or updates a JavaScript web resource (by name) and adds it to the run's FIX. The client naming convention is enforced (blocking). Requires an approved plan (runId + planHash).")]
    public Task<WebResourceOperationResult> UpsertAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Web resource name following the client convention (e.g. cts_/js/invoice_form.js).")] string name,
        [Description("The JavaScript content.")] string javascript,
        [Description("Display name. Defaults to the name.")] string? displayName = null,
        [Description("Description.")] string? description = null,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, async id =>
        {
            var resultat = await _webResources.UpsertAsync(
                id, new UpsertWebResourceInput(name, javascript, displayName, description), cancellationToken);
            return resultat with { SourceWarning = SourceWarning() };
        });
    }

    [McpServerTool(Name = "publish_webresource")]
    [Description("Publishes a web resource so the change is live in the apps. Requires an approved plan (runId + planHash).")]
    public Task<WebResourceOperationResult> PublishAsync(
        [Description("Run id (GUID) returned by start_run.")] string runId,
        [Description("SHA-256 hash of the approved plan (checked by the write gate).")] string planHash,
        [Description("Name of the web resource to publish.")] string name,
        CancellationToken cancellationToken = default)
    {
        return ExecuteAsync(runId, id => _webResources.PublishAsync(id, name, cancellationToken));
    }

    [McpServerTool(Name = "get_webresource")]
    [Description("Returns the PUBLISHED content of a JavaScript web resource, with its id and managed state. Read it before upsert_webresource on an existing resource: an upsert replaces the whole content, so writing without reading destroys anything changed outside D365ConsultantAgent. Read-only — no run and no plan needed.")]
    public async Task<WebResourceContent> ReadAsync(
        [Description("Web resource name (e.g. cts_/js/invoice_form.js).")] string name,
        CancellationToken cancellationToken = default)
    {
        try
        {
            return await _webResources.ReadAsync(name, cancellationToken)
                ?? throw new McpException(
                    $"No web resource is named '{name}' in this environment. "
                    + "Check the name — a form's libraries are listed by get_form_xml, "
                    + "and a command's script by list_command_buttons.");
        }
        catch (Exception ex) when (ex is DataverseGatewayException or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }

    private static async Task<WebResourceOperationResult> ExecuteAsync(
        string runId, Func<Guid, Task<WebResourceOperationResult>> operation)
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
            or NamingConventionViolationException
            or WebResourceLintException
            or ClientProfileMissingException
            or InvalidOperationException
            or DataverseGatewayException
            or ArgumentException)
        {
            throw new McpException(ex.Message);
        }
    }
}
