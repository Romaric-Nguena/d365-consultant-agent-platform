using D365ConsultantAgent.Core.Abstractions;
using Microsoft.Extensions.Configuration;

namespace D365ConsultantAgent.Dataverse;

/// <summary>
/// Résolveur par défaut (F-605) : lit le pointeur depuis la **configuration d'hôte** — user-secrets
/// et variables d'environnement en dev, provider Key Vault mutualisé en prod. C'est le comportement
/// d'avant F-605 ; s'en servir partout laisse le mono-instance strictement inchangé (rétro-compat).
/// </summary>
public sealed class ConfigurationSecretResolver : ISecretResolver
{
    private readonly IConfiguration _configuration;

    public ConfigurationSecretResolver(IConfiguration configuration)
    {
        _configuration = configuration;
    }

    public string? Resolve(string secretRef) =>
        string.IsNullOrWhiteSpace(secretRef) ? null : _configuration[secretRef];
}
