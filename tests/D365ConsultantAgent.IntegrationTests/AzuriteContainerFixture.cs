using DotNet.Testcontainers.Builders;
using DotNet.Testcontainers.Containers;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// Disposable Azurite container (same image as infra/docker-compose.dev.yml), built with the
/// generic Testcontainers builder — no extra package. The account key below is the well-known
/// public Azurite development key, not a secret.
/// </summary>
public sealed class AzuriteContainerFixture : IAsyncLifetime
{
    private const string WellKnownAzuriteKey =
        "Eby8vdM02xNOcqFlqUwJPLlmEtlCDXJ1OUzFT50uSRZ6IFsuFq2UVErCz4I6tq/K1SZFPTOtr/KBHBeksoGMGw==";

    private readonly IContainer _container = new ContainerBuilder()
        .WithImage("mcr.microsoft.com/azure-storage/azurite")
        .WithPortBinding(10000, assignRandomHostPort: true)
        .WithWaitStrategy(Wait.ForUnixContainer().UntilPortIsAvailable(10000))
        .Build();

    public string BlobConnectionString =>
        "DefaultEndpointsProtocol=http;AccountName=devstoreaccount1;" +
        $"AccountKey={WellKnownAzuriteKey};" +
        $"BlobEndpoint=http://127.0.0.1:{_container.GetMappedPublicPort(10000)}/devstoreaccount1;";

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

[CollectionDefinition("azurite")]
public sealed class AzuriteCollection : ICollectionFixture<AzuriteContainerFixture>;
