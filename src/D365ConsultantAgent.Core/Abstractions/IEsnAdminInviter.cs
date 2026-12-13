namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>
/// Résultat d'une invitation d'admin d'ESN (F-1006). En mode **automatique** (Graph configuré),
/// <see cref="Oid"/> est l'identifiant de l'invité — la console le rattache aussitôt à l'ESN. En
/// mode **manuel** (défaut, aucun droit Graph), <see cref="Oid"/> est nul et <see cref="Note"/>
/// porte la marche à suivre côté portail.
///
/// <see cref="RoleAssigned"/> dit si le rôle applicatif <c>Esn.Admin</c> a pu être assigné. Sans lui,
/// l'invité **existe mais ne peut pas se connecter** : la console exige une assignation de rôle
/// (F-603, <c>appRoleAssignmentRequired</c>) — constaté en réel le 22/07/2026 (AADSTS50105). Un
/// invité sans rôle n'est donc pas une erreur silencieuse : <see cref="Note"/> l'annonce.
/// </summary>
public sealed record EsnAdminInvite(
    string? Oid, string? RedeemUrl, bool Automated, string? Note, bool RoleAssigned = false);

/// <summary>
/// Invite l'admin d'une ESN à la console (F-1006, option A d'ADR-015). L'émission de l'identité
/// Entra reste une opération de la **plateforme** (identité managée de l'AdminApi), jamais du code
/// applicatif à la main : l'implémentation Graph n'est active que si l'exploitant a accordé le droit
/// <c>User.Invite.All</c>. Le défaut ne fait rien (mode manuel), pour ne jamais exiger de privilège.
/// </summary>
public interface IEsnAdminInviter
{
    Task<EsnAdminInvite> InviteAsync(string email, CancellationToken cancellationToken = default);
}

/// <summary>Puits par défaut : n'invite pas (aucun droit Graph requis) et renvoie la marche à suivre manuelle.</summary>
public sealed class ManualEsnAdminInviter : IEsnAdminInviter
{
    public Task<EsnAdminInvite> InviteAsync(string email, CancellationToken cancellationToken = default) =>
        Task.FromResult(new EsnAdminInvite(
            Oid: null,
            RedeemUrl: null,
            Automated: false,
            Note: $"Invitation automatique désactivée. Invitez « {email} » comme invité dans Entra, assignez-lui le rôle Esn.Admin (sans ce rôle la connexion est refusée — AADSTS50105), puis rattachez son oid à l'ESN."));
}
