using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Dataverse;

namespace D365ConsultantAgent.Jobs;

/// <summary>
/// Résout la connexion Azure DevOps **effective** pour le tenant courant (F-701, volet ADO) : la
/// sienne (<c>ConnectionsJson.ado</c>, PAT résolu depuis Key Vault via la configuration — I9), ou
/// la connexion d'**instance** en repli. <see cref="AdoOptions.TargetBranch"/> et
/// <see cref="AdoOptions.DeliveryState"/> sont portés par le JSON de connexion **depuis F-704** ;
/// laissés vides, ils retombent sur les défauts d'instance. Zéro régression : un tenant sans
/// connexion ADO propre obtient exactement la connexion d'instance d'avant F-701.
///
/// <para>Attention au défaut d'instance de <see cref="AdoOptions.DeliveryState"/> : « Resolved »
/// appartient au process <b>Agile</b> et n'existe ni en Basic ni en Scrum. Un client dont le champ
/// reste vide hérite donc d'un état que son projet refusera — c'est la cause de l'alerte #48.</para>
/// </summary>
public static class TenantAdoResolver
{
    public static AdoOptions Resolve(string? connectionsJson, AdoOptions instance, ISecretResolver secrets)
    {
        var tenant = connectionsJson is null ? null : TenantConnectionsReader.ReadAdo(connectionsJson, secrets);
        if (tenant is null)
        {
            return instance;
        }

        return new AdoOptions
        {
            OrgUrl = tenant.OrgUrl,
            Project = tenant.Project,
            Repo = tenant.Repo,
            PatProvider = tenant.PatProvider,
            // F-704 : portés par la connexion du tenant s'ils y sont, sinon hérités de l'instance.
            TargetBranch = string.IsNullOrWhiteSpace(tenant.TargetBranch) ? instance.TargetBranch : tenant.TargetBranch!,
            DeliveryState = string.IsNullOrWhiteSpace(tenant.DeliveryState) ? instance.DeliveryState : tenant.DeliveryState,
        };
    }
}
