using D365ConsultantAgent.Dataverse;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// F-701 : le cache de passerelles Dataverse. Une connexion sans URL rend la passerelle « non
/// configurée » partagée (refus propre, comme avant F-701) ; une même connexion est réutilisée.
/// </summary>
public class DataverseGatewayCacheTests
{
    [Fact]
    public void An_empty_connection_yields_the_shared_unconfigured_gateway()
    {
        var cache = new DataverseGatewayCache();

        var a = cache.GetOrCreate(new DataverseConnectionOptions { Url = string.Empty });
        var b = cache.GetOrCreate(new DataverseConnectionOptions { Url = "   " });

        a.Should().BeSameAs(b, "no URL anywhere → the one shared 'unconfigured' gateway (pre-F-701 behaviour)");
    }

    [Fact]
    public void The_same_connection_reuses_one_gateway()
    {
        var cache = new DataverseGatewayCache();
        var options = new DataverseConnectionOptions
        {
            Url = "https://org.crm.dynamics.com", AuthMode = DataverseAuthMode.ClientSecret, ClientId = "id",
        };

        var a = cache.GetOrCreate(options);
        var b = cache.GetOrCreate(options);

        a.Should().BeSameAs(b, "same signature → one pooled connection reused, not reopened per request");
    }

    [Fact]
    public void A_cached_gateway_survives_the_per_request_dispose()
    {
        // Régression F-701 : la passerelle est résolue en `scoped`, donc la DI appelle Dispose() à
        // la fin de CHAQUE requête. Comme le cache la partage, ce Dispose() ne doit PAS fermer la
        // connexion — sinon la 2ᵉ requête et les suivantes lèvent ObjectDisposedException (exactement
        // le bug observé en prod après le passage singleton→scoped).
        var cache = new DataverseGatewayCache();
        var options = new DataverseConnectionOptions
        {
            Url = "https://org.crm.dynamics.com", AuthMode = DataverseAuthMode.ClientSecret, ClientId = "id",
        };

        var gateway = cache.GetOrCreate(options);

        // Fin de la 1ʳᵉ requête : la DI dispose l'instance scoped.
        ((IDisposable)gateway).Dispose();

        // La connexion partagée n'a pas été fermée : une 2ᵉ résolution rend la MÊME instance,
        // toujours utilisable. (Sans le drapeau `Shared`, ce Dispose() aurait fermé le ServiceClient.)
        var again = cache.GetOrCreate(options);
        again.Should().BeSameAs(gateway, "a per-request Dispose() must leave the pooled connection intact");
    }
}
