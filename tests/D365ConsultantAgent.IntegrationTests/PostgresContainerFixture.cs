using Testcontainers.PostgreSql;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// One disposable PostgreSQL 16 container (same image as infra/docker-compose.dev.yml)
/// shared by every test of the "postgres" collection.
///
/// <para><b>Pourquoi <c>max_connections</c> est relevé.</b> Chaque classe de test bout-en-bout
/// démarre une application web complète, donc ses propres pools EF Core. Le défaut de PostgreSQL
/// (100) a été atteint le 30/07/2026 en ajoutant la cinquième — la suite tombait alors sur
/// <c>53300: sorry, too many clients already</c>, et l'erreur frappait des tests **sans rapport**
/// avec la nouveauté, ce qui envoie chercher le défaut au mauvais endroit. Le plafond n'est pas
/// une limite qu'on repousse par confort : il est ici arbitraire pour une base jetable, alors que
/// le symptôme, lui, coûte cher à diagnostiquer.</para>
/// </summary>
public sealed class PostgresContainerFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:16")
        .WithCommand("-c", "max_connections=300")
        .Build();

    public string ConnectionString => _container.GetConnectionString();

    public Task InitializeAsync() => _container.StartAsync();

    public Task DisposeAsync() => _container.DisposeAsync().AsTask();
}

[CollectionDefinition("postgres")]
public sealed class PostgresCollection : ICollectionFixture<PostgresContainerFixture>;
