using D365ConsultantAgent.ControlPlane;
using D365ConsultantAgent.Core.Abstractions;
using FluentAssertions;
using Xunit;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// F-605 : le résolveur de secrets d'une ESN est lié au **coffre de cette ESN** (URI issu de
/// l'entité, jamais de l'appelant). Par construction, il ne peut pas lire le coffre d'une autre —
/// c'est l'isolation. Un pointeur absent du coffre (ou de style configuration) retombe sur l'hôte.
/// </summary>
public class KeyVaultSecretResolverTests
{
    private sealed class MapResolver : ISecretResolver
    {
        private readonly Dictionary<string, string> _map;
        public MapResolver(Dictionary<string, string> map) => _map = map;
        public string? Resolve(string secretRef) => _map.GetValueOrDefault(secretRef);
    }

    [Fact]
    public void It_only_ever_queries_its_own_vault()
    {
        var queried = new List<Uri>();
        var resolver = new KeyVaultSecretResolver(
            "https://esn-a-kv.vault.azure.net/",
            fallback: new MapResolver([]),
            fetch: uri => { queried.Add(uri); return uri.Host.StartsWith("esn-a-kv") ? "secret-A" : null; });

        resolver.Resolve("DataverseSecret").Should().Be("secret-A");
        queried.Should().OnlyContain(u => u.Host == "esn-a-kv.vault.azure.net",
            "un résolveur lié au coffre de l'ESN A ne tape jamais le coffre d'une autre ESN");
        queried.Single().AbsolutePath.Should().Be("/secrets/DataverseSecret");
    }

    [Fact]
    public void A_secret_absent_from_the_vault_falls_back_to_the_host_config()
    {
        var resolver = new KeyVaultSecretResolver(
            "https://esn-empty-kv.vault.azure.net/",
            fallback: new MapResolver(new() { ["DataverseSecret"] = "from-config" }),
            fetch: _ => null); // le coffre ne connaît pas ce secret

        resolver.Resolve("DataverseSecret").Should().Be("from-config", "repli config, jamais d'échec dur");
    }

    [Fact]
    public void A_config_style_pointer_is_never_sent_to_the_vault()
    {
        var queried = false;
        var resolver = new KeyVaultSecretResolver(
            "https://esn-a-kv.vault.azure.net/",
            fallback: new MapResolver(new() { ["Section:Key"] = "cfg" }),
            fetch: _ => { queried = true; return "should-not-happen"; });

        resolver.Resolve("Section:Key").Should().Be("cfg");
        queried.Should().BeFalse("un nom invalide pour Key Vault (« : ») va directement à la config, pas au coffre");
    }
}
