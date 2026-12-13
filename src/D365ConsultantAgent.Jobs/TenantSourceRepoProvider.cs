using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Dataverse;

namespace D365ConsultantAgent.Jobs;

/// <summary>
/// Dépôts de **code source** du tenant courant (F-707), lus dans sa <c>ConnectionsJson</c> — même
/// résolution *scoped* que la passerelle Dataverse (F-701) et le WorkTracker.
///
/// <para>Avant, la liste des dépôts à indexer venait de <c>D365ConsultantAgent:CodeIndex:Repos</c>, une
/// configuration d'**hôte** : sur une instance multi-client, chaque client voyait donc les dépôts du
/// serveur et jamais les siens. C'était le dernier composant resté au niveau hôte dans une
/// architecture devenue multi-client partout ailleurs.</para>
///
/// <para>Aucun dépôt déclaré → liste vide, et l'indexation retombe sur la configuration d'instance
/// (mono-client historique, zéro régression).</para>
/// </summary>
public sealed class TenantSourceRepoProvider : ISourceRepoProvider
{
    private readonly IReadOnlyList<SourceRepo> _repos;

    public TenantSourceRepoProvider(string? connectionsJson, ISecretResolver secrets)
    {
        var ado = connectionsJson is null ? null : TenantConnectionsReader.ReadAdo(connectionsJson, secrets);
        _repos = ado?.SourceRepos is { Count: > 0 } declared
            ? declared.Select(r => new SourceRepo(r.Repo, r.Branch)).ToList()
            : [];
    }

    public IReadOnlyList<SourceRepo> GetSourceRepos() => _repos;
}
