using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Dataverse;
using Microsoft.Extensions.Configuration;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// Proposition #33 : <c>ISecretResolver.Resolve</c> est synchrone alors que le coffre fait de l'I/O
/// réseau. Appelé depuis une fabrique d'injection de dépendances — synchrone par nature — cela
/// bloquait un thread du pool par résolution ; sur un plan à un seul cœur, les requêtes s'empilaient.
///
/// <para>Le correctif n'est pas « tout passer en asynchrone » : le secret n'est utilisé qu'à
/// l'ouverture de la connexion, dans une méthode **déjà** asynchrone. On transporte donc le
/// **pointeur** et on résout au point d'usage — ce qui est aussi l'esprit de I9.</para>
/// </summary>
public class DeferredSecretResolutionTests
{
    private sealed class CountingResolver(string? value) : ISecretResolver
    {
        public int SyncCalls { get; private set; }

        public int AsyncCalls { get; private set; }

        public string? Resolve(string secretRef)
        {
            SyncCalls++;
            return value;
        }

        public Task<string?> ResolveAsync(string secretRef, CancellationToken cancellationToken = default)
        {
            AsyncCalls++;
            return Task.FromResult(value);
        }
    }

    private const string Json = """
        {"dataverse":{"url":"https://org.crm4.dynamics.com","authMode":"ClientSecret",
         "clientId":"app-id","tenantId":"tid","secretRef":"Tenants:acme:Dataverse"}}
        """;

    [Fact]
    public void Reading_a_connection_touches_no_secret_store()
    {
        // C'est le point : la lecture se fait dans une fabrique d'injection **synchrone**. Aucun
        // appel au coffre ne doit y avoir lieu, ni synchrone ni asynchrone.
        var secrets = new CountingResolver("app-secret");

        var options = TenantConnectionsReader.ReadDataverse(Json, secrets);

        options.Should().NotBeNull();
        secrets.SyncCalls.Should().Be(0, "résoudre ici bloquerait un thread du pool");
        secrets.AsyncCalls.Should().Be(0, "rien ne doit être résolu tant que la connexion n'est pas ouverte");
    }

    [Fact]
    public async Task The_secret_is_resolved_asynchronously_at_use_time()
    {
        var secrets = new CountingResolver("app-secret");
        var options = TenantConnectionsReader.ReadDataverse(Json, secrets)!;

        var secret = await options.SecretProvider!(default);

        secret.Should().Be("app-secret");
        secrets.AsyncCalls.Should().Be(1);
        secrets.SyncCalls.Should().Be(0, "le chemin bloquant ne doit plus être emprunté");
    }

    [Fact]
    public void A_connection_without_a_pointer_carries_no_provider()
    {
        // Connexion sans secret déclaré : rien à différer, et surtout rien à appeler à l'ouverture.
        const string sansSecret = """
            {"dataverse":{"url":"https://org.crm4.dynamics.com","authMode":"ClientSecret","clientId":"app-id"}}
            """;

        TenantConnectionsReader.ReadDataverse(sansSecret, new CountingResolver("x"))!
            .SecretProvider.Should().BeNull();
    }

    [Fact]
    public async Task A_resolver_that_does_no_io_still_works_through_the_async_path()
    {
        // L'implémentation par défaut de ResolveAsync délègue au chemin synchrone : les résolveurs
        // sans I/O (configuration d'hôte) n'ont rien à redéfinir.
        // Le cast est nécessaire : ResolveAsync est une implémentation **par défaut d'interface**,
        // donc accessible par le contrat, pas par le type concret. C'est voulu — cela oblige à
        // dépendre de l'abstraction.
        ISecretResolver configuration = new ConfigurationSecretResolver(
            new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Tenants:acme:Dataverse"] = "depuis-la-config" })
                .Build());

        (await configuration.ResolveAsync("Tenants:acme:Dataverse")).Should().Be("depuis-la-config");
    }
}
