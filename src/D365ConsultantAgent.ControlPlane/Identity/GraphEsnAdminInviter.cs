using System.Text;
using System.Text.Json;
using Azure.Core;
using Azure.Identity;
using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.ControlPlane;

/// <summary>
/// Invite l'admin d'une ESN via **Microsoft Graph** (F-1006, option A), authentifié par l'**identité
/// managée** de l'AdminApi (aucune clé — I9) : jeton <see cref="DefaultAzureCredential"/> + appel REST
/// <c>POST /invitations</c>. Actif seulement si l'exploitant a accordé le droit <c>User.Invite.All</c>
/// à l'identité managée (sinon l'appel échoue et on retombe proprement sur la marche à suivre
/// manuelle). Aucune dépendance nouvelle.
/// </summary>
public sealed class GraphEsnAdminInviter : IEsnAdminInviter
{
    private static readonly DefaultAzureCredential Credential = new();
    private static readonly HttpClient Http = new();

    private readonly string _redirectUrl;
    private readonly string? _consoleSpObjectId;
    private readonly string? _esnAdminRoleId;

    /// <param name="consoleSpObjectId">
    /// Service principal de l'app **console** : cible de l'assignation de rôle. Sans lui (ou sans le
    /// droit <c>AppRoleAssignment.ReadWrite.All</c>), l'invité est créé mais **ne peut pas se
    /// connecter** — la console exige un rôle assigné (F-603) ; le résultat le signale alors.
    /// </param>
    /// <param name="esnAdminRoleId">Identifiant du rôle applicatif <c>Esn.Admin</c> sur cette app.</param>
    public GraphEsnAdminInviter(string redirectUrl, string? consoleSpObjectId = null, string? esnAdminRoleId = null)
    {
        _redirectUrl = string.IsNullOrWhiteSpace(redirectUrl) ? "https://localhost" : redirectUrl;
        _consoleSpObjectId = consoleSpObjectId;
        _esnAdminRoleId = esnAdminRoleId;
    }

    public async Task<EsnAdminInvite> InviteAsync(string email, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        try
        {
            var token = Credential.GetToken(new TokenRequestContext(["https://graph.microsoft.com/.default"]), cancellationToken);
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://graph.microsoft.com/v1.0/invitations")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new
                    {
                        invitedUserEmailAddress = email,
                        inviteRedirectUrl = _redirectUrl,
                        sendInvitationMessage = true,
                    }),
                    Encoding.UTF8,
                    "application/json"),
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token.Token);

            using var response = await Http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                return new EsnAdminInvite(null, null, false,
                    $"L'invitation Graph a échoué ({(int)response.StatusCode}) — vérifiez que l'identité managée a le droit User.Invite.All.");
            }

            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(cancellationToken));
            var root = document.RootElement;
            var oid = root.TryGetProperty("invitedUser", out var user) && user.TryGetProperty("id", out var id)
                ? id.GetString()
                : null;
            var redeemUrl = root.TryGetProperty("inviteRedeemUrl", out var redeem) ? redeem.GetString() : null;

            // Sans rôle assigné, l'invité existe mais se fait refuser à la connexion (AADSTS50105).
            var (roleAssigned, roleNote) = oid is null
                ? (false, null)
                : await TryAssignAdminRoleAsync(oid, token.Token, cancellationToken);

            return new EsnAdminInvite(oid, redeemUrl, Automated: true, Note: roleNote, RoleAssigned: roleAssigned);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or AuthenticationFailedException)
        {
            return new EsnAdminInvite(null, null, false, $"Invitation indisponible : {ex.Message}");
        }
    }

    /// <summary>
    /// Assigne le rôle <c>Esn.Admin</c> sur l'app console. Exige le droit
    /// <c>AppRoleAssignment.ReadWrite.All</c> ; en cas d'échec on ne casse pas l'invitation — on rend
    /// la marche à suivre, car l'invité serait sinon bloqué sans que personne ne le sache.
    /// </summary>
    private async Task<(bool Assigned, string? Note)> TryAssignAdminRoleAsync(
        string oid, string token, CancellationToken cancellationToken)
    {
        // Ce message est la seule chose que l'exploitant aura sous les yeux : il doit contenir TOUT
        // ce qui bloque la première connexion, pas seulement le rôle. Une version antérieure ne
        // parlait que du rôle, sans dire lequel ni prévenir que l'assignation par groupe exige une
        // licence Entra P1 — l'invité a donc enchaîné trois murs (AADSTS50105, puis mauvais rôle,
        // puis « Need admin approval ») en croyant chaque fois avoir terminé.
        const string manual = "Invité créé, mais le rôle n'a pas pu être assigné automatiquement. "
            + "Dans Entra → Applications d'entreprise → D365ConsultantAgent Console → Utilisateurs et groupes, "
            + "assignez-lui le rôle Esn.Admin (Esn.Consultant est en lecture seule : il ne pourrait pas "
            + "onboarder de client). Assignez l'utilisateur DIRECTEMENT — passer par un groupe de sécurité "
            + "exige une licence Entra ID P1. Sans rôle, la connexion est refusée (AADSTS50105). "
            + "Et si c'est votre premier invité, accordez une fois le consentement administrateur "
            + "sur cette application, sinon il verra « Need admin approval » à l'authentification.";

        if (string.IsNullOrWhiteSpace(_consoleSpObjectId) || string.IsNullOrWhiteSpace(_esnAdminRoleId))
        {
            return (false, manual);
        }

        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Post,
                $"https://graph.microsoft.com/v1.0/servicePrincipals/{_consoleSpObjectId}/appRoleAssignedTo")
            {
                Content = new StringContent(
                    JsonSerializer.Serialize(new { principalId = oid, resourceId = _consoleSpObjectId, appRoleId = _esnAdminRoleId }),
                    Encoding.UTF8,
                    "application/json"),
            };
            request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);

            using var response = await Http.SendAsync(request, cancellationToken);
            return response.IsSuccessStatusCode ? (true, null) : (false, manual);
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException)
        {
            return (false, manual);
        }
    }
}
