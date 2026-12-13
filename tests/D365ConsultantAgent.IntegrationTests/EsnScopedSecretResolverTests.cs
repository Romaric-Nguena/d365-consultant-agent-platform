using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.Core.Abstractions;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// F-605 (incrément 3) : sur le chemin d'écriture du MCP, les secrets d'un client se résolvent dans
/// le coffre de **son ESN** — déduit du tenant de la requête, jamais choisi par l'appelant. Un client
/// sans ESN (ou dont l'ESN n'a pas de coffre) retombe sur la config d'hôte : zéro régression.
/// </summary>
[Collection("postgres")]
public class EsnScopedSecretResolverTests
{
    private readonly PostgresContainerFixture _fixture;

    public EsnScopedSecretResolverTests(PostgresContainerFixture fixture) => _fixture = fixture;

    private sealed class Tenant(string schema) : ITenantContext
    {
        public string TenantSchema => schema;
    }

    private sealed class Map(Dictionary<string, string> map) : ISecretResolver
    {
        public string? Resolve(string secretRef) => map.GetValueOrDefault(secretRef);
    }

    [Fact]
    public async Task A_clients_secret_resolves_from_its_own_esns_vault()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var esns = new EsnRegistry(_fixture.ConnectionString);
        var esn = await esns.UpsertAsync($"esn{suffix}", cancellationToken: default, keyVaultUri: $"https://kv-{suffix}.vault.azure.net/");
        var schema = $"cli{suffix}";
        await new TenantRegistry(_fixture.ConnectionString).RegisterAsync(schema, "Client " + suffix);
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(schema);
        await esns.AttachTenantAsync(schema, esn.Id);

        string? vaultUsed = null;
        var resolver = new EsnScopedSecretResolver(new Tenant(schema), esns, new Map([]),
            forVault: (uri, fallback) => { vaultUsed = uri; return new Map(new() { ["DataverseSecret"] = "from-esn-vault" }); });

        resolver.Resolve("DataverseSecret").Should().Be("from-esn-vault");
        vaultUsed.Should().Be($"https://kv-{suffix}.vault.azure.net/", "le coffre est celui de l'ESN du client, pas un autre");
    }

    [Fact]
    public async Task A_client_without_an_esn_vault_falls_back_to_the_host_config()
    {
        var suffix = Guid.NewGuid().ToString("N")[..8];
        var esns = new EsnRegistry(_fixture.ConnectionString);
        // ESN sans coffre.
        var esn = await esns.UpsertAsync($"esn{suffix}");
        var schema = $"cli{suffix}";
        await new TenantRegistry(_fixture.ConnectionString).RegisterAsync(schema, "Client " + suffix);
        await new TenantSchemaManager(_fixture.ConnectionString).EnsureTenantAsync(schema);
        await esns.AttachTenantAsync(schema, esn.Id);

        var vaultBuilt = false;
        var resolver = new EsnScopedSecretResolver(new Tenant(schema), esns,
            new Map(new() { ["DataverseSecret"] = "from-config" }),
            forVault: (_, _) => { vaultBuilt = true; return new Map([]); });

        resolver.Resolve("DataverseSecret").Should().Be("from-config");
        vaultBuilt.Should().BeFalse("sans coffre d'ESN, on ne construit aucun résolveur de coffre — repli config direct");
    }

    [Fact]
    public void An_unresolved_tenant_falls_back_to_the_host_config()
    {
        var esns = new EsnRegistry(_fixture.ConnectionString);
        var resolver = new EsnScopedSecretResolver(new Tenant(string.Empty), esns,
            new Map(new() { ["DataverseSecret"] = "from-config" }));

        resolver.Resolve("DataverseSecret").Should().Be("from-config", "pas de tenant résolu → config, jamais un coffre deviné");
    }
}
