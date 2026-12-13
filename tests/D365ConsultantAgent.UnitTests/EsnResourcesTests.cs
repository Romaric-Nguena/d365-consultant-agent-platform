using D365ConsultantAgent.ControlPlane;
using FluentAssertions;
using Npgsql;
using Xunit;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// F-605 : la résolution des ressources par ESN est **pure** et **rétro-compatible** — le pointeur
/// de l'ESN prime, son absence retombe sur la ressource d'instance mutualisée (mono-instance inchangé).
/// </summary>
public class EsnResourcesTests
{
    private const string Instance = "Host=db.internal;Port=5432;Database=d365agent;Username=app;Password=secret";

    [Fact]
    public void An_esn_database_swaps_only_the_database_name()
    {
        var resolved = EsnResources.ControlPlaneConnection(Instance, "d365agent_esn_contoso");

        var builder = new NpgsqlConnectionStringBuilder(resolved);
        builder.Database.Should().Be("d365agent_esn_contoso", "la base devient une fonction de l'ESN");
        builder.Host.Should().Be("db.internal", "hôte et identifiants d'instance sont conservés");
        builder.Username.Should().Be("app");
        builder.Password.Should().Be("secret");
    }

    [Fact]
    public void No_dedicated_database_keeps_the_instance_connection_verbatim()
    {
        EsnResources.ControlPlaneConnection(Instance, null).Should().Be(Instance);
        EsnResources.ControlPlaneConnection(Instance, "   ").Should().Be(Instance);
    }

    [Fact]
    public void The_esn_container_and_vault_win_over_the_instance_defaults_but_fall_back_when_absent()
    {
        EsnResources.ArtifactContainer("d365agent-artifacts", "contoso-artifacts").Should().Be("contoso-artifacts");
        EsnResources.ArtifactContainer("d365agent-artifacts", null).Should().Be("d365agent-artifacts");

        EsnResources.KeyVaultUri("https://host-kv.vault.azure.net/", "https://contoso-kv.vault.azure.net/")
            .Should().Be("https://contoso-kv.vault.azure.net/");
        EsnResources.KeyVaultUri("https://host-kv.vault.azure.net/", null)
            .Should().Be("https://host-kv.vault.azure.net/");
        EsnResources.KeyVaultUri(null, null).Should().BeNull("aucun coffre câblé nulle part → null, jamais deviné");
    }
}
