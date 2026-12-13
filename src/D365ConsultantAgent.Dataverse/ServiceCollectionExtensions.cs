using D365ConsultantAgent.Core.Abstractions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace D365ConsultantAgent.Dataverse;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the Dataverse gateway (F-701: **per-tenant routing**). The gateway is now
    /// **scoped** and resolved from the current tenant's own connection when it has one
    /// (<c>ClientProfile.ConnectionsJson</c> via <see cref="ICurrentTenantConnectionSource"/>),
    /// falling back to the **instance** configuration otherwise. Gateways are cached per unique
    /// connection (<see cref="DataverseGatewayCache"/>) so a connection is opened once and reused.
    ///
    /// Zero regression by construction: a tenant with no connection of its own → instance config →
    /// the exact same gateway as before F-701; and if no <see cref="ICurrentTenantConnectionSource"/>
    /// is registered (e.g. isolated tests), the instance config is used unconditionally.
    /// </summary>
    public static IServiceCollection AddDataverseGateway(this IServiceCollection services, IConfiguration configuration)
    {
        var instanceOptions = configuration.GetSection(DataverseConnectionOptions.SectionName).Get<DataverseConnectionOptions>()
            ?? new DataverseConnectionOptions();
        services.AddSingleton(instanceOptions);
        services.AddSingleton<DataverseGatewayCache>();

        services.AddScoped<IDataverseGateway>(provider =>
        {
            var cache = provider.GetRequiredService<DataverseGatewayCache>();
            var instance = provider.GetRequiredService<DataverseConnectionOptions>();
            var source = provider.GetService<ICurrentTenantConnectionSource>();
            // F-605 : les secrets se résolvent via ISecretResolver — coffre de l'ESN quand le host en
            // enregistre un (scoped), sinon config d'hôte. Repli config si rien n'est enregistré (tests isolés).
            // Repli des tests isolés uniquement : les hôtes réels (MCP, AdminApi) enregistrent un
            // ISecretResolver qui porte déjà la chaîne complète — coffre de l'ESN, puis coffre
            // mutualisé de l'instance, puis configuration (proposition #31).
            var secrets = provider.GetService<ISecretResolver>() ?? new ConfigurationSecretResolver(configuration);

            var tenantJson = source?.GetConnectionsJson();
            var resolved = (tenantJson is null ? null : TenantConnectionsReader.ReadDataverse(tenantJson, secrets))
                ?? instance;
            return cache.GetOrCreate(resolved);
        });

        services.AddScoped<IFixSolutionService, FixSolutionService>();
        services.AddScoped<IFixComponentService, FixComponentService>();
        services.AddScoped<ISchemaService, SchemaService>();
        services.AddScoped<IViewService, ViewService>();
        services.AddScoped<IWebResourceService, WebResourceService>();
        services.AddScoped<IFixPublishService, FixPublishService>();
        services.AddScoped<IRunClosureService, RunClosureService>();
        services.AddScoped<IFormService, FormService>();
        services.AddScoped<IPluginRegistrationService, PluginRegistrationService>();
        services.AddScoped<ICommandBarService, CommandBarService>();
        return services;
    }

    internal sealed class UnconfiguredDataverseGateway : IDataverseGateway
    {
        private static DataverseGatewayException NotConfigured() => new(
            "No Dataverse environment is configured for this tenant. " +
            "Set the 'Dataverse' section (Url, AuthMode, credentials) via user-secrets — see README.md.");

        public Task<DataverseEnvironmentInfo> GetEnvironmentInfoAsync(CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<IReadOnlyList<DataversePublisher>> ListPublishersAsync(CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<Guid> CreateSolutionAsync(DataverseSolutionSpec spec, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task AddSolutionComponentAsync(string s, int t, Guid c, bool a, bool d, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task RemoveSolutionComponentAsync(string s, int t, Guid c, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<IReadOnlyList<SolutionComponentInfo>> GetSolutionComponentsAsync(string s, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<IReadOnlyList<DataverseDependency>> RetrieveMissingDependenciesAsync(string s, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<DataversePublisher> GetSolutionPublisherAsync(string s, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<DataverseTableCreation> CreateTableAsync(DataverseTableSpec spec, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<Guid> CreateColumnAsync(DataverseColumnSpec spec, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<DataverseRelationshipCreation> CreateOneToManyRelationshipAsync(DataverseRelationshipSpec spec, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<Guid> CreateGlobalOptionSetAsync(DataverseOptionSetSpec spec, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<Guid> UpdateTableAsync(DataverseTableUpdateSpec spec, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<Guid> UpdateColumnAsync(DataverseColumnUpdateSpec spec, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<Guid> UpdateGlobalOptionSetAsync(DataverseOptionSetUpdateSpec spec, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<DataverseTableInfo> GetTableInfoAsync(string t, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<Guid> CreateViewAsync(DataverseViewSpec spec, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<DataverseViewInfo> GetViewAsync(Guid v, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task UpdateViewAsync(Guid v, string f, string l, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task PublishTableAsync(string t, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<DataverseWebResourceInfo?> GetWebResourceAsync(string n, bool includeContent = false, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<DataverseWebResourceUpsert> UpsertWebResourceAsync(DataverseWebResourceSpec spec, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task PublishWebResourceAsync(Guid w, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<byte[]> ExportSolutionAsync(string s, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<Guid> CreateModelDrivenAppAsync(DataverseAppSpec spec, string solutionUniqueName, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task AddAppComponentsAsync(Guid a, IReadOnlyList<DataverseComponentRef> c, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<DataverseAppValidation> ValidateAppAsync(Guid a, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task PublishAppAsync(Guid a, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<Guid?> FindAppByUniqueNameAsync(string u, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<IReadOnlyList<DataverseAppSummary>> ListAppsAsync(bool m = false, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<bool?> IsAppManagedAsync(Guid a, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<IReadOnlyList<DataverseCanvasApp>> ListCanvasAppsAsync(bool m = false, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<DataverseCanvasApp?> GetCanvasAppAsync(Guid a, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<IReadOnlyList<DataverseFlow>> ListFlowsAsync(bool m = false, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<DataverseFlow?> GetFlowAsync(Guid f, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task UpdateFlowClientDataAsync(Guid f, string c, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task RemoveAppComponentsAsync(Guid a, IReadOnlyList<DataverseComponentRef> c, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<Guid?> ResolveAppComponentIdAsync(string t, string n, string? tab = null, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<DataverseSiteMapUpsert> UpsertAppSiteMapAsync(Guid a, string x, string u, string sol, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<IReadOnlyList<DataverseAppComponent>> ListAppComponentsAsync(Guid a, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<IReadOnlyList<DataverseSiteMap>> GetAppSiteMapsAsync(Guid a, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task DeleteSolutionAsync(string s, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<Guid> CreatePublisherAsync(DataversePublisherSpec spec, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<DataverseFormInfo> GetFormAsync(string t, string? f = null, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task UpdateFormXmlAsync(Guid formId, string formXml, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<Guid> RegisterPluginStepAsync(DataversePluginStepSpec spec, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<Guid?> FindPluginStepAsync(string stepName, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task SetPluginStepStateAsync(Guid stepId, bool disabled, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task DeletePluginStepAsync(Guid stepId, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<IReadOnlyList<DataversePluginRegistration>> ListPluginRegistrationsAsync(string? assemblyName = null, string? tableLogicalName = null, bool includeManaged = false, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<DataversePluginTraceReport> ReadPluginTracesAsync(PluginTraceQuery query, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<DataversePluginAssemblyResult> RegisterPluginAssemblyAsync(DataversePluginAssemblySpec spec, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<DataversePluginPackageResult> RegisterPluginPackageAsync(DataversePluginPackageSpec spec, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<IReadOnlyList<DataverseCommandInfo>> ListCommandsAsync(string t, int? location = null, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<Guid> CreateCommandAsync(DataverseCommandSpec spec, string solutionUniqueName, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task UpdateCommandAsync(Guid commandId, DataverseCommandUpdate update, string solutionUniqueName, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<string> GetTableLogicalNameByMetadataIdAsync(Guid m, CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<IReadOnlyList<MetadataTableSnapshot>> RetrieveAllTablesAsync(CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<IReadOnlyList<MetadataSolutionSnapshot>> ListSolutionsSnapshotAsync(CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<IReadOnlyList<MetadataFormSnapshot>> ListFormsSnapshotAsync(CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<IReadOnlyList<MetadataViewSnapshot>> ListViewsSnapshotAsync(CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<IReadOnlyList<MetadataPluginStepSnapshot>> ListPluginStepsSnapshotAsync(CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<IReadOnlyList<MetadataFlowSnapshot>> ListFlowsSnapshotAsync(CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<IReadOnlyList<MetadataBusinessRuleSnapshot>> ListBusinessRulesSnapshotAsync(CancellationToken cancellationToken = default) =>
            throw NotConfigured();

        public Task<Guid> GetTableMetadataIdAsync(string tableLogicalName, CancellationToken cancellationToken = default) =>
            throw NotConfigured();
    }
}
