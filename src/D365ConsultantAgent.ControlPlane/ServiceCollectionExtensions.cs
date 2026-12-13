using Azure.Identity;
using Azure.Storage.Blobs;
using D365ConsultantAgent.ControlPlane.Artifacts;
using D365ConsultantAgent.ControlPlane.Repositories;
using D365ConsultantAgent.ControlPlane.Services;
using D365ConsultantAgent.Core.Abstractions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace D365ConsultantAgent.ControlPlane;

public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers the control database services. The per-request <see cref="ControlPlaneDbContext"/>
    /// is bound to the tenant resolved by the ambient <see cref="ITenantContext"/> (registered by
    /// the host — HTTP middleware in the MCP server, explicit context in jobs and tests).
    /// </summary>
    public static IServiceCollection AddControlPlane(
        this IServiceCollection services,
        string baseConnectionString,
        int inlinePayloadMaxBytes = PayloadOffloadingActionLogStore.DefaultInlinePayloadMaxBytes)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseConnectionString);

        services.AddSingleton(_ => new TenantSchemaManager(baseConnectionString));

        services.AddDbContext<ControlPlaneDbContext>((provider, options) =>
        {
            var tenant = provider.GetRequiredService<ITenantContext>();
            TenantSchemaName.Validate(tenant.TenantSchema);

            var connectionString = new NpgsqlConnectionStringBuilder(baseConnectionString)
            {
                SearchPath = tenant.TenantSchema,
            }.ConnectionString;

            options.UseNpgsql(
                connectionString,
                npgsql =>
                {
                    npgsql.MigrationsHistoryTable(
                        ControlPlaneDbContextOptionsFactory.MigrationsHistoryTableName,
                        tenant.TenantSchema);

                    // #116 : sous une rafale d'appels, l'OUVERTURE d'une connexion expirait
                    // (`Npgsql ---> TimeoutException`) et le tool rendait un 500/504 nu. Une panne
                    // transitoire du plan de contrôle n'est pas une panne du produit : on réessaie.
                    npgsql.EnableRetryOnFailure(
                        ControlPlaneDbContextOptionsFactory.MaxRetries,
                        ControlPlaneDbContextOptionsFactory.RetryDelay,
                        errorCodesToAdd: null);
                });
        });

        services.TryAddSingleton(TimeProvider.System);
        // Annuaire identité → tenant (F-701) : rattache un appelant à son client/env, hors schéma
        // tenant (public). Singleton comme les autres annuaires (raw SQL, pas d'EF par tenant).
        services.TryAddSingleton(_ => new IdentityTenantMap(baseConnectionString));
        // Annuaire des ESN (F-604) : pivot de la tenancy par chemin `/mcp/{esn}/{env}` et de
        // l'habilitation (tid → ESN) côté MCP comme côté AdminApi.
        services.TryAddSingleton(_ => new EsnRegistry(baseConnectionString));
        // Source de la connexion Dataverse du tenant courant (F-701) : consommée par la couche
        // Dataverse pour router vers l'environnement du tenant, repli sur la config d'instance.
        services.AddScoped<ICurrentTenantConnectionSource, CurrentTenantConnectionSource>();
        services.AddScoped<IRunRepository, RunRepository>();
        services.AddScoped<IClientProfileRepository, ClientProfileRepository>();
        services.AddScoped<IRunLifecycleService, RunLifecycleService>();
        services.AddScoped<IComponentLockService, ComponentLockService>();
        services.AddScoped<IApprovalService, ApprovalService>();
        // Appelant anonyme par défaut : les hôtes qui authentifient (MCP en mode Entra,
        // AdminApi derrière Easy Auth) remplacent cet enregistrement par un contexte de requête.
        services.TryAddScoped<ICallerContext>(_ => new AnonymousCallerContext());
        services.AddScoped<IUsageRecorder, UsageRecorder>();

        // Action log: append-only store, automatically decorated with payload offloading
        // when an IArtifactStore is registered (large payloads → artifact + reference).
        services.AddScoped<ActionLogStore>();
        services.AddScoped<IActionLogStore>(provider =>
        {
            var inner = provider.GetRequiredService<ActionLogStore>();
            var artifacts = provider.GetService<IArtifactStore>();
            return artifacts is null
                ? inner
                : new PayloadOffloadingActionLogStore(inner, artifacts, inlinePayloadMaxBytes);
        });

        return services;
    }

    /// <summary>Local development artifact store rooted at <paramref name="rootPath"/>.</summary>
    public static IServiceCollection AddFileSystemArtifactStore(this IServiceCollection services, string rootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        services.AddScoped<IArtifactStore>(provider =>
            new FileSystemArtifactStore(rootPath, provider.GetRequiredService<ITenantContext>()));
        return services;
    }

    /// <summary>Azure Blob artifact store (Azurite in dev). One container for all tenants; blob names are tenant-prefixed.</summary>
    public static IServiceCollection AddAzureBlobArtifactStore(
        this IServiceCollection services,
        string connectionString,
        string containerName = "artifacts")
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        services.AddSingleton(_ => new BlobContainerClient(connectionString, containerName));
        return AddArtifactStoreCore(services);
    }

    /// <summary>
    /// Blob artifact store authenticated by the host's MANAGED IDENTITY (F-601): no account
    /// key anywhere — access is granted by the Storage Blob Data Contributor role assignment
    /// provisioned with the infrastructure (invariant I9).
    /// </summary>
    public static IServiceCollection AddAzureBlobArtifactStoreWithIdentity(
        this IServiceCollection services,
        Uri blobServiceUri,
        string containerName = "artifacts")
    {
        ArgumentNullException.ThrowIfNull(blobServiceUri);
        services.AddSingleton(_ => new BlobContainerClient(
            new Uri(blobServiceUri, containerName), new DefaultAzureCredential()));
        return AddArtifactStoreCore(services);
    }

    private static IServiceCollection AddArtifactStoreCore(IServiceCollection services)
    {
        services.AddScoped<IArtifactStore>(provider => new AzureBlobArtifactStore(
            provider.GetRequiredService<BlobContainerClient>(),
            provider.GetRequiredService<ITenantContext>()));
        return services;
    }
}
