using System.Collections.Concurrent;
using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.Dataverse;

/// <summary>
/// Cache de passerelles Dataverse par connexion (F-701). Le transport MCP étant sans état et le
/// gateway désormais résolu par tenant, ce cache **singleton** évite de rouvrir une connexion
/// (`ServiceClient`) à chaque requête : une connexion unique par signature (url + mode + identité)
/// est créée une fois puis réutilisée. Une connexion sans URL rend la passerelle « non
/// configurée » partagée, qui refuse proprement (message actionnable), comme avant F-701.
/// </summary>
public sealed class DataverseGatewayCache : IDisposable
{
    private static readonly IDataverseGateway Unconfigured =
        new ServiceCollectionExtensions.UnconfiguredDataverseGateway();

    private readonly ConcurrentDictionary<string, IDataverseGateway> _gateways = new(StringComparer.Ordinal);

    public IDataverseGateway GetOrCreate(DataverseConnectionOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Url))
        {
            return Unconfigured;
        }

        var key = string.Join('|', options.Url, options.AuthMode, options.ClientId, options.Username, options.TenantId);
        return _gateways.GetOrAdd(key, _ => new ServiceClientDataverseGateway(options) { Shared = true });
    }

    public void Dispose()
    {
        foreach (var gateway in _gateways.Values)
        {
            // Ces passerelles ignorent Dispose() (possédées par le cache) : on libère réellement ici.
            if (gateway is ServiceClientDataverseGateway shared)
            {
                shared.DisposeShared();
            }
            else
            {
                (gateway as IDisposable)?.Dispose();
            }
        }

        _gateways.Clear();
    }
}
