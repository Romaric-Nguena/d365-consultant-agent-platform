using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// Base test double for <see cref="IDataverseGateway"/>: every member throws unless overridden,
/// so a test only implements what it exercises and interface growth stays painless.
/// </summary>
public abstract class DataverseGatewayStubBase : IDataverseGateway
{
    /// <summary>
    /// L10a — application model-driven. Inertes par defaut : une doublure qui ne s'y interesse pas
    /// n'a rien a declarer, celle qui teste l'app redefinit ce dont elle a besoin.
    /// </summary>
    public virtual Task<Guid> CreateModelDrivenAppAsync(
        DataverseAppSpec spec, string solutionUniqueName, CancellationToken cancellationToken = default) =>
        Task.FromResult(Guid.NewGuid());

    public virtual Task AddAppComponentsAsync(
        Guid appId, IReadOnlyList<DataverseComponentRef> components, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public virtual Task<DataverseAppValidation> ValidateAppAsync(
        Guid appId, CancellationToken cancellationToken = default) =>
        Task.FromResult(new DataverseAppValidation(true, []));

    public virtual Task PublishAppAsync(Guid appId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public virtual Task<IReadOnlyList<DataverseAppSummary>> ListAppsAsync(
        bool includeManaged = false, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DataverseAppSummary>>([]);

    public virtual Task<bool?> IsAppManagedAsync(Guid appId, CancellationToken cancellationToken = default) =>
        Task.FromResult<bool?>(false);

    public virtual Task<IReadOnlyList<DataverseCanvasApp>> ListCanvasAppsAsync(
        bool includeManaged = false, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DataverseCanvasApp>>([]);

    public virtual Task<DataverseCanvasApp?> GetCanvasAppAsync(
        Guid canvasAppId, CancellationToken cancellationToken = default) =>
        Task.FromResult<DataverseCanvasApp?>(null);

    public virtual Task<IReadOnlyList<DataverseFlow>> ListFlowsAsync(
        bool includeManaged = false, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DataverseFlow>>([]);

    public virtual Task<DataverseFlow?> GetFlowAsync(Guid flowId, CancellationToken cancellationToken = default) =>
        Task.FromResult<DataverseFlow?>(null);

    public virtual Task UpdateFlowClientDataAsync(
        Guid flowId, string clientData, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public virtual Task<Guid?> FindAppByUniqueNameAsync(
        string uniqueName, CancellationToken cancellationToken = default) =>
        Task.FromResult<Guid?>(null);

    public virtual Task RemoveAppComponentsAsync(
        Guid appId, IReadOnlyList<DataverseComponentRef> components, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public virtual Task<Guid?> ResolveAppComponentIdAsync(
        string componentType, string name, string? table = null, CancellationToken cancellationToken = default) =>
        Task.FromResult<Guid?>(null);

    public virtual Task<DataverseSiteMapUpsert> UpsertAppSiteMapAsync(
        Guid appId, string siteMapXml, string uniqueName, string solutionUniqueName,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(new DataverseSiteMapUpsert(Guid.NewGuid(), Created: true));

    public virtual Task<IReadOnlyList<DataverseAppComponent>> ListAppComponentsAsync(
        Guid appId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DataverseAppComponent>>([]);

    public virtual Task<IReadOnlyList<DataverseSiteMap>> GetAppSiteMapsAsync(
        Guid appId, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DataverseSiteMap>>([]);

    /// <summary>
    /// #52 — nommer les composants. Virtuelle ici pour que chaque doublure choisisse : par defaut,
    /// aucun nom, ce qui reproduit fidelement un hote qui ne sait pas les lire.
    /// </summary>
    public virtual Task<IReadOnlyDictionary<Guid, DataverseComponentName>> ResolveComponentNamesAsync(
        IReadOnlyList<DataverseComponentRef> components, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyDictionary<Guid, DataverseComponentName>>(
            new Dictionary<Guid, DataverseComponentName>());

    public virtual Task<DataverseEnvironmentInfo> GetEnvironmentInfoAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<Guid> CreateSolutionAsync(DataverseSolutionSpec spec, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task AddSolutionComponentAsync(string solutionUniqueName, int componentType, Guid componentId, bool addRequiredComponents, bool doNotIncludeSubcomponents, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task RemoveSolutionComponentAsync(string solutionUniqueName, int componentType, Guid componentId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<IReadOnlyList<SolutionComponentInfo>> GetSolutionComponentsAsync(string solutionUniqueName, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<IReadOnlyList<DataverseDependency>> RetrieveMissingDependenciesAsync(string solutionUniqueName, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<DataversePublisher> GetSolutionPublisherAsync(string solutionUniqueName, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<DataverseTableCreation> CreateTableAsync(DataverseTableSpec spec, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<Guid> CreateColumnAsync(DataverseColumnSpec spec, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<DataverseRelationshipCreation> CreateOneToManyRelationshipAsync(DataverseRelationshipSpec spec, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<Guid> CreateGlobalOptionSetAsync(DataverseOptionSetSpec spec, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<Guid> UpdateTableAsync(DataverseTableUpdateSpec spec, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<Guid> UpdateColumnAsync(DataverseColumnUpdateSpec spec, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<Guid> UpdateGlobalOptionSetAsync(DataverseOptionSetUpdateSpec spec, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<DataverseTableInfo> GetTableInfoAsync(string tableLogicalName, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<Guid> CreateViewAsync(DataverseViewSpec spec, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<DataverseViewInfo> GetViewAsync(Guid viewId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task UpdateViewAsync(Guid viewId, string fetchXml, string layoutXml, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task PublishTableAsync(string tableLogicalName, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<DataverseWebResourceInfo?> GetWebResourceAsync(string name, bool includeContent = false, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<DataverseWebResourceUpsert> UpsertWebResourceAsync(DataverseWebResourceSpec spec, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task PublishWebResourceAsync(Guid webResourceId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<byte[]> ExportSolutionAsync(string solutionUniqueName, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task DeleteSolutionAsync(string solutionUniqueName, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<Guid> CreatePublisherAsync(DataversePublisherSpec spec, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<DataverseFormInfo> GetFormAsync(string tableLogicalName, string? formName = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task UpdateFormXmlAsync(Guid formId, string formXml, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<Guid> RegisterPluginStepAsync(DataversePluginStepSpec spec, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<Guid?> FindPluginStepAsync(string stepName, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task SetPluginStepStateAsync(Guid stepId, bool disabled, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task DeletePluginStepAsync(Guid stepId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<IReadOnlyList<DataversePluginRegistration>> ListPluginRegistrationsAsync(
        string? assemblyName = null, string? tableLogicalName = null, bool includeManaged = false, CancellationToken cancellationToken = default) =>
        Task.FromResult<IReadOnlyList<DataversePluginRegistration>>([]);

    public virtual Task<DataversePluginTraceReport> ReadPluginTracesAsync(
        PluginTraceQuery query, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<DataversePluginAssemblyResult> RegisterPluginAssemblyAsync(DataversePluginAssemblySpec spec, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<DataversePluginPackageResult> RegisterPluginPackageAsync(DataversePluginPackageSpec spec, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<IReadOnlyList<DataverseCommandInfo>> ListCommandsAsync(string tableLogicalName, int? location = null, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<Guid> CreateCommandAsync(DataverseCommandSpec spec, string solutionUniqueName, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task UpdateCommandAsync(Guid commandId, DataverseCommandUpdate update, string solutionUniqueName, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<string> GetTableLogicalNameByMetadataIdAsync(Guid metadataId, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<Guid> GetTableMetadataIdAsync(string tableLogicalName, CancellationToken cancellationToken = default) =>
        Task.FromResult(Guid.Empty);

    public virtual Task<IReadOnlyList<MetadataTableSnapshot>> RetrieveAllTablesAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<IReadOnlyList<MetadataSolutionSnapshot>> ListSolutionsSnapshotAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<IReadOnlyList<MetadataFormSnapshot>> ListFormsSnapshotAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<IReadOnlyList<MetadataViewSnapshot>> ListViewsSnapshotAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<IReadOnlyList<MetadataPluginStepSnapshot>> ListPluginStepsSnapshotAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<IReadOnlyList<MetadataFlowSnapshot>> ListFlowsSnapshotAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();

    public virtual Task<IReadOnlyList<MetadataBusinessRuleSnapshot>> ListBusinessRulesSnapshotAsync(CancellationToken cancellationToken = default) =>
        throw new NotSupportedException();
}

/// <summary>Profile-less tenant: naming conventions fall back to the product defaults.</summary>
public sealed class NullProfileRepository : IClientProfileRepository
{
    public Task<D365ConsultantAgent.Core.Domain.ClientProfile?> GetAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult<D365ConsultantAgent.Core.Domain.ClientProfile?>(null);

    public Task<D365ConsultantAgent.Core.Domain.ClientProfile> UpsertAsync(D365ConsultantAgent.Core.Domain.ClientProfile profile, CancellationToken cancellationToken = default) =>
        Task.FromResult(profile);
}
