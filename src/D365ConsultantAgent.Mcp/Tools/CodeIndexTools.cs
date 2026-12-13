using System.ComponentModel;
using D365ConsultantAgent.Core.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

[McpServerToolType]
public sealed class CodeIndexTools
{
    private readonly ICodeIndexService _codeIndex;

    public CodeIndexTools(ICodeIndexService codeIndex)
    {
        _codeIndex = codeIndex;
    }

    // Environment-level job (clones configured repos, writes the knowledge base): not run-bound,
    // therefore not behind the I2 gate — journaled and usage-tracked by the service.
    [McpServerTool(Name = "index_code_repos")]
    [Description("Indexes the CLIENT'S declared source repositories (read through the Azure DevOps API — no working copy) into the knowledge base: C# classes and methods with plugin heuristics (entities, messages), and JavaScript web resources with the tables and columns they touch. Idempotent — it replaces the whole 'code' scope. IMPORTANT: read 'repos' and 'warning' before concluding. A repository that yields ZERO source file is reported by name with its branch, because that is almost always a wrong BRANCH in the client record rather than a client without code — and an index left empty makes every later search return nothing, which is not proof that the code does not exist.")]
    public async Task<CodeIndexResult> IndexAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await _codeIndex.IndexReposAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or TimeoutException)
        {
            throw new McpException(ex.Message);
        }
    }

    [McpServerTool(Name = "search_code_index")]
    [Description("Searches the client's indexed source code (C# and JavaScript) by entity name, message, class or method name. Returns each handler with its repo, file and code excerpt. IMPORTANT: read 'indexIsEmpty' and 'warning' before concluding — an empty result means either 'no match' or 'nothing was ever indexed', and the two lead to opposite conclusions.")]
    public async Task<CodeSearchResult> SearchAsync(
        [Description("Text to search: entity logical name (e.g. quote), message (e.g. Update), class or method name.")] string text,
        [Description("Max results (default 10, cap 50).")] int maxResults = 10,
        CancellationToken cancellationToken = default)
    {
        return await _codeIndex.SearchAsync(text, maxResults, cancellationToken);
    }
}
