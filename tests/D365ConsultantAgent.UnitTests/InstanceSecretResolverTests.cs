using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.Core.Abstractions;
using FluentAssertions;
using Microsoft.Extensions.Configuration;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// Proposition #31 : le coffre n'était consulté que si l'ESN en avait un **dédié** (offre premium).
/// Le cas **mutualisé**, qui est le nominal, n'y avait aucun accès — il fallait donc un app setting
/// par secret, sur l'AdminApi **et** sur le MCP, soit deux commandes <c>az</c> et deux redémarrages
/// **par client onboardé**. Le Bicep posait pourtant déjà <c>D365ConsultantAgent__KeyVault__Uri</c>… qu'aucun
/// code ne lisait.
/// </summary>
public class InstanceSecretResolverTests
{
    private sealed class Fallback(string? value) : ISecretResolver
    {
        public int Calls { get; private set; }

        public string? Resolve(string secretRef)
        {
            Calls++;
            return value;
        }
    }

    private static IConfiguration Config(string? vaultUri) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(vaultUri is null
                ? []
                : new Dictionary<string, string?> { [InstanceSecretResolver.VaultUriKey] = vaultUri })
            .Build();

    [Fact]
    public void Without_an_instance_vault_the_fallback_is_returned_untouched()
    {
        // Dev local et tests : aucun coffre configuré → comportement d'avant, zéro régression.
        var fallback = new Fallback("depuis-la-config");

        InstanceSecretResolver.Wrap(Config(null), fallback).Should().BeSameAs(fallback);
        InstanceSecretResolver.Wrap(Config("   "), fallback).Should().BeSameAs(fallback);
    }

    [Fact]
    public void With_an_instance_vault_the_resolver_is_layered_in_front_of_the_configuration()
    {
        var fallback = new Fallback("depuis-la-config");

        var resolved = InstanceSecretResolver.Wrap(Config("https://coffre.vault.azure.net/"), fallback);

        resolved.Should().NotBeSameAs(fallback, "le coffre doit être interrogé avant la configuration");
    }

    [Fact]
    public void A_secret_absent_from_the_vault_still_falls_back_to_the_configuration()
    {
        // Un coffre injoignable ou un secret absent ne doit pas couper un client dont le secret est
        // encore déclaré en configuration — c'est ce qui rend la bascule progressive.
        var fallback = new Fallback("depuis-la-config");
        var resolved = InstanceSecretResolver.Wrap(
            Config("https://coffre.example/"), fallback,
            // Coffre simulé qui ne trouve rien : viser un vrai coffre paierait une acquisition de
            // jeton et alourdirait la suite unitaire de 25 s (mesuré).
            forVault: (_, next) => new KeyVaultSecretResolver("https://coffre.example/", next, _ => null));

        resolved.Resolve("Dataverse--ClientSecret").Should().Be("depuis-la-config");
        fallback.Calls.Should().BeGreaterThan(0);
    }

    [Fact]
    public void The_esn_vault_still_takes_precedence_over_the_instance_vault()
    {
        // Chaîne complète : coffre de l'ESN (offre premium) → coffre mutualisé → configuration.
        // Une ESN dédiée ne doit jamais voir ses secrets résolus par le coffre partagé.
        var fallback = new Fallback("depuis-la-config");
        var ordre = new List<string>();

        var instance = InstanceSecretResolver.Wrap(
            Config("https://mutualise.example/"), fallback,
            forVault: (_, next) => new KeyVaultSecretResolver("https://mutualise.example/", next,
                _ => { ordre.Add("mutualise"); return null; }));

        var esn = new KeyVaultSecretResolver("https://esn.example/", instance,
            _ => { ordre.Add("esn"); return "depuis-le-coffre-esn"; });

        esn.Resolve("Dataverse--ClientSecret").Should().Be("depuis-le-coffre-esn");
        // Le coffre mutualisé n'est même pas interrogé : l'ESN dédiée reste étanche.
        ordre.Should().Equal(["esn"]);
    }

    [Fact]
    public void The_configuration_key_is_the_one_the_bicep_already_sets()
    {
        // Le réglage existe déjà sur les deux applications déployées : ce correctif ne demande
        // aucune commande `az` supplémentaire, il lit ce qui était posé et ignoré.
        InstanceSecretResolver.VaultUriKey.Should().Be("D365ConsultantAgent:KeyVault:Uri");
    }
}
