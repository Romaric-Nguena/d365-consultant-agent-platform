using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.ControlPlane;

/// <summary>
/// Résolveur de secrets **cadré par l'ESN du tenant courant** (F-605, incrément 3), pour le chemin
/// d'écriture du MCP. À la première résolution, il déduit l'ESN du tenant de la requête, puis lit
/// dans **le coffre de cette ESN** (<see cref="KeyVaultSecretResolver"/>) si elle en a un, sinon
/// retombe sur la configuration d'hôte (<paramref name="_fallback"/>). Le tenant vient du contexte
/// de requête (résolu en amont depuis le jeton) : l'appelant ne choisit donc jamais quel coffre est
/// lu — c'est l'isolation. Résolution paresseuse et mémoïsée : une seule recherche d'ESN par requête.
/// </summary>
public sealed class EsnScopedSecretResolver : ISecretResolver
{
    private readonly ITenantContext _tenant;
    private readonly EsnRegistry _esns;
    private readonly ISecretResolver _fallback;
    private readonly Func<string, ISecretResolver, ISecretResolver> _forVault;
    private ISecretResolver? _resolved;

    public EsnScopedSecretResolver(
        ITenantContext tenant,
        EsnRegistry esns,
        ISecretResolver fallback,
        Func<string, ISecretResolver, ISecretResolver>? forVault = null)
    {
        _tenant = tenant;
        _esns = esns;
        _fallback = fallback;
        _forVault = forVault ?? ((vaultUri, fallbackResolver) => new KeyVaultSecretResolver(vaultUri, fallbackResolver));
    }

    public string? Resolve(string secretRef) => (_resolved ??= Build()).Resolve(secretRef);

    /// <summary>
    /// Chemin non bloquant (proposition #33). La recherche de l'ESN reste synchrone : c'est **une**
    /// requête SQL locale, mémorisée pour la requête — la contention venait du coffre, pas d'elle.
    /// </summary>
    public Task<string?> ResolveAsync(string secretRef, CancellationToken cancellationToken = default) =>
        (_resolved ??= Build()).ResolveAsync(secretRef, cancellationToken);

    private ISecretResolver Build()
    {
        var schema = _tenant.TenantSchema;
        if (string.IsNullOrWhiteSpace(schema))
        {
            return _fallback;
        }

        // Recherche synchrone (une fois par requête) : pas de contexte de synchronisation en
        // ASP.NET Core, et c'est une seule requête SQL avant l'ouverture du gateway.
        var esn = _esns.FindEsnForTenantAsync(schema).GetAwaiter().GetResult();
        return string.IsNullOrWhiteSpace(esn?.KeyVaultUri)
            ? _fallback
            : _forVault(esn.KeyVaultUri, _fallback);
    }
}
