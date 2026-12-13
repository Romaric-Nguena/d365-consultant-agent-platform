using System.ComponentModel;
using D365ConsultantAgent.Core.Abstractions;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace D365ConsultantAgent.Mcp.Tools;

[McpServerToolType]
public sealed class KnowledgeTools
{
    private readonly IMetadataSnapshotService _snapshots;
    private readonly IKnowledgeStore _store;
    private readonly IActionLogStore _journal;

    public KnowledgeTools(IMetadataSnapshotService snapshots, IKnowledgeStore store, IActionLogStore journal)
    {
        _snapshots = snapshots;
        _store = store;
        _journal = journal;
    }

    /// <summary>
    /// Âge de l'index, avec le signal certain quand il existe : un tool d'écriture ayant réussi
    /// depuis l'instantané prouve que l'index ne porte pas ce changement (#56).
    /// </summary>
    private async Task<KnowledgeFreshness> FreshnessAsync(CancellationToken cancellationToken)
    {
        var snapshot = await _store.GetLatestSnapshotAsync(cancellationToken);
        var ecriture = snapshot is null
            ? null
            : await _journal.LastWriteToolSinceAsync(snapshot.TakenAtUtc, cancellationToken);

        return KnowledgeFreshness.Describe(
            snapshot, DateTime.UtcNow, KnowledgeFreshness.DefaultStaleAfterHours, ecriture);
    }

    // Environment-level job (reads Dataverse, writes the knowledge base/Git): not tied to a run,
    // therefore not behind the I2 gate — journaled and usage-tracked by the service.
    [McpServerTool(Name = "search_metadata_index")]
    [Description("Searches the knowledge base: by name, component type (table/solution/form/view/pluginstep/flow/businessrule), owning table, and full-text over the component payloads. Cross queries: text=<column> + componentType=view finds the views referencing that column; text=<column> + componentType=businessrule finds the business rules that read, set, hide or lock it — the usual cause of a column that stays empty on a form.")]
    public async Task<IndexedSearchResult> SearchAsync(
        [Description("Text to search (names, display names, payload — supports logical names like cts_delay).")] string? text = null,
        [Description("Component type filter: table, solution, form, view, pluginstep, flow, businessrule.")] string? componentType = null,
        [Description("Owning table filter (forms/views), e.g. cts_invoice.")] string? parentTable = null,
        [Description("Max results (default 25, cap 200).")] int maxResults = 25,
        CancellationToken cancellationToken = default)
    {
        var hits = await _store.SearchAsync(
            new KnowledgeSearchQuery(text, componentType, parentTable, maxResults), cancellationToken);
        var snapshot = await _store.GetLatestSnapshotAsync(cancellationToken);
        if (hits.Count == 0 && snapshot is null)
        {
            throw new McpException("The knowledge base is empty: run run_metadata_snapshot first.");
        }

        // #56 : la fraîcheur voyage AVEC le résultat. Une liste vide rendue seule est indiscernable
        // d'une absence réelle — c'est ce qui a produit une cartographie fausse le 30/07.
        return new IndexedSearchResult(await FreshnessAsync(cancellationToken), hits);
    }

    [McpServerTool(Name = "get_component_definition")]
    [Description("Returns the full normalized JSON definition of one component from the knowledge base (table with its columns, view with its FetchXML, form with its FormXML...).")]
    public async Task<IndexedComponentDefinition> GetComponentDefinitionAsync(
        [Description("Component type: table, solution, form, view, pluginstep, flow, businessrule.")] string componentType,
        [Description("Component name (logical name for tables, display name for forms/views).")] string name,
        [Description("Owning table (disambiguates forms/views sharing a name).")] string? parentTable = null,
        CancellationToken cancellationToken = default)
    {
        var definition = await _store.GetComponentDefinitionAsync(componentType, name, parentTable, cancellationToken);
        var freshness = await FreshnessAsync(cancellationToken);

        // Une définition PRÉSENTE peut être périmée dans son contenu : c'est exactement ce qui est
        // arrivé le 30/07, où la table existait mais sans deux colonnes livrées l'avant-veille.
        // L'absence, elle, est signalée avec l'âge de l'index — sans quoi « introuvable » se lit
        // comme « inexistant ».
        return definition is not null
            ? new IndexedComponentDefinition(freshness, definition)
            : throw new McpException(
                $"No '{componentType}' named '{name}'{(parentTable is null ? string.Empty : $" on '{parentTable}'")} "
                + $"in the knowledge base. {freshness.Warning ?? "Run run_metadata_snapshot if the environment changed."}");
    }

    [McpServerTool(Name = "run_metadata_snapshot")]
    [Description("Extracts the environment metadata (tables, solutions, forms, views, plugin steps, flows, business rules), commits the normalized JSON under metadata/ when a repo is configured, archives it and reloads the knowledge base (idempotent).")]
    public async Task<MetadataSnapshotResult> RunAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            return await _snapshots.RunSnapshotAsync(cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidOperationException or DataverseGatewayException or TimeoutException)
        {
            throw new McpException(ex.Message);
        }
    }
}

/// <summary>
/// Un résultat de recherche <b>et</b> l'âge de l'index qui l'a produit (#56). Les deux voyagent
/// ensemble parce qu'ils ne veulent rien dire l'un sans l'autre : une liste vide sur un index à jour
/// prouve une absence, la même liste sur un index périmé ne prouve rien du tout.
/// </summary>
public sealed record IndexedSearchResult(KnowledgeFreshness Index, IReadOnlyList<KnowledgeSearchHit> Hits);

/// <summary>Une définition de composant, et l'âge de l'index qui la porte.</summary>
public sealed record IndexedComponentDefinition(KnowledgeFreshness Index, string Definition);
