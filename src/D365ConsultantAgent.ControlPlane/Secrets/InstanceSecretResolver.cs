using D365ConsultantAgent.Core.Abstractions;
using Microsoft.Extensions.Configuration;

namespace D365ConsultantAgent.ControlPlane;

/// <summary>
/// Résolveur de secrets **de l'instance** : le coffre mutualisé de la plateforme, puis la
/// configuration d'hôte en repli (proposition #31).
///
/// <para><b>Le problème qu'il supprime</b> : jusqu'ici le coffre n'était consulté que si l'ESN
/// disposait d'un coffre **dédié** (F-605, offre premium). Le cas **mutualisé**, qui est le nominal,
/// n'avait aucun accès au coffre — donc pour qu'un secret client soit résoluble il fallait poser
/// **un app setting par secret**, sur l'AdminApi **et** sur le MCP, soit deux commandes <c>az</c> et
/// deux redémarrages **par client onboardé**. C'est exactement la friction que la console avait
/// supprimée côté consultants (F-1008), restée intacte côté secrets.</para>
///
/// <para>Ironie du constat : le Bicep posait déjà <c>D365ConsultantAgent__KeyVault__Uri</c> sur les deux
/// applications… et <b>aucun code ne le lisait</b>. Onboarder un client redevient : ranger le secret
/// dans le coffre, le nommer dans la console. Aucun redéploiement.</para>
///
/// <para>La chaîne complète devient : coffre de l'<b>ESN</b> (si dédié) → coffre de l'<b>instance</b>
/// → configuration d'hôte. L'invariant I9 est inchangé — on ne manipule que des <b>pointeurs</b>, la
/// valeur ne quitte jamais le coffre pour la base ou la console.</para>
/// </summary>
public static class InstanceSecretResolver
{
    /// <summary>URI du coffre mutualisé, posé par le Bicep sur chaque application.</summary>
    public const string VaultUriKey = "D365ConsultantAgent:KeyVault:Uri";

    /// <summary>
    /// Intercale le coffre mutualisé devant <paramref name="fallback"/> (la configuration d'hôte).
    /// Sans coffre configuré (dev local, tests), on rend le repli tel quel — comportement d'avant,
    /// donc zéro régression.
    ///
    /// <para>Le repli est <b>passé en paramètre</b> plutôt que construit ici : le résolveur de
    /// configuration vit dans <c>D365ConsultantAgent.Dataverse</c> et le coffre dans <c>D365ConsultantAgent.ControlPlane</c>,
    /// deux projets qui ne se référencent pas. L'inversion garde ce graphe intact.</para>
    /// </summary>
    /// <param name="forVault">
    /// Fabrique du résolveur de coffre. Injectable pour les tests, comme dans
    /// <see cref="EsnScopedSecretResolver"/> : sans cela, éprouver la chaîne obligerait à viser un
    /// vrai coffre et à payer une acquisition de jeton — 25 s ajoutées à la suite unitaire, mesuré.
    /// </param>
    public static ISecretResolver Wrap(
        IConfiguration configuration,
        ISecretResolver fallback,
        Func<string, ISecretResolver, ISecretResolver>? forVault = null)
    {
        var vaultUri = configuration[VaultUriKey];

        return string.IsNullOrWhiteSpace(vaultUri)
            ? fallback
            : (forVault ?? ((uri, next) => new KeyVaultSecretResolver(uri, next)))(vaultUri, fallback);
    }
}
