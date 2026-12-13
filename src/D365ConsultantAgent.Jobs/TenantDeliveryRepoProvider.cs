using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Dataverse;

namespace D365ConsultantAgent.Jobs;

/// <summary>
/// Dépôt de <b>livraison</b> du tenant courant, lu dans sa <c>ConnectionsJson</c> — pendant de
/// <see cref="TenantSourceRepoProvider"/> pour ce qu'on écrit plutôt que pour ce qu'on lit.
///
/// <para>L'information existait déjà (<c>ado.repo</c>, le dépôt où atterrissent les PR de
/// solutions) ; ce qui manquait, c'était de s'en servir pour situer la copie de travail. La
/// destination des snapshots restait <c>D365ConsultantAgent:Snapshots:RepoPath</c>, un chemin d'<b>hôte</b>
/// partagé par tous les clients.</para>
///
/// <para>Aucun dépôt déclaré → nul, et les snapshots retombent sur la configuration d'instance
/// (mono-client historique, zéro régression).</para>
/// </summary>
public sealed class TenantDeliveryRepoProvider : IDeliveryRepoProvider
{
    private readonly DeliveryRepo? _repo;

    public TenantDeliveryRepoProvider(string? connectionsJson, ISecretResolver secrets)
    {
        var ado = connectionsJson is null ? null : TenantConnectionsReader.ReadAdo(connectionsJson, secrets);
        _repo = string.IsNullOrWhiteSpace(ado?.Repo)
            ? null
            : new DeliveryRepo(ado!.Repo, string.IsNullOrWhiteSpace(ado.TargetBranch) ? "main" : ado.TargetBranch!);
    }

    public DeliveryRepo? GetDeliveryRepo() => _repo;
}
