using System.Security.Claims;
using D365ConsultantAgent.Mcp;
using FluentAssertions;
using Microsoft.Identity.Web;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// #64 — l'identité de l'appelant doit être l'<c>oid</c>, jamais le <c>sub</c>.
///
/// <para><b>Le défaut.</b> Constaté le 03/08/2026 : une identité correctement rattachée dans la
/// console recevait « Caller is not attached to any environment ». La bibliothèque JWT <b>renomme</b>
/// les revendications en URI WS-Federation (<c>MapInboundClaims</c>), donc <c>FindFirst("oid")</c>
/// rendait null. Le repli descendait alors sur <c>NameIdentifier</c>, qui <b>existe</b> mais porte le
/// <c>sub</c> — un identifiant <b>par paire application/utilisateur</b>, différent de l'oid.</para>
///
/// <para><b>Pourquoi c'était muet.</b> Le repli n'a pas échoué : il a rendu <i>un autre
/// identifiant</i>, plausible et faux. Aucun rattachement ne pouvait correspondre, et le journal
/// d'audit (I5) attribuait les actions à une valeur que la console ne montre nulle part. Un null
/// franc aurait été moins coûteux qu'une valeur crédible.</para>
///
/// <para>Ces tests figent les trois cas : nom court, nom renommé, et l'absence des deux — qui doit
/// rendre <b>null</b> plutôt que de se rabattre sur autre chose.</para>
/// </summary>
public class CallerIdentityClaimsTests
{
    private const string Oid = "10000000-0000-4000-8000-b97dbf2d87e0";
    private const string Sub = "sub-par-paire-application-utilisateur";

    private static ClaimsPrincipal Jeton(params (string Type, string Valeur)[] revendications) =>
        new(new ClaimsIdentity(revendications.Select(r => new Claim(r.Type, r.Valeur)), "Test"));

    [Fact]
    public void The_short_claim_name_is_read()
    {
        McpAppFactory.ReadCallerIdentityForTests(Jeton((ClaimConstants.Oid, Oid))).Should().Be(Oid);
    }

    [Fact]
    public void The_renamed_claim_is_read_too()
    {
        // Le cas réel : la bibliothèque a substitué l'URI, et c'est CE jeton que le serveur reçoit.
        McpAppFactory.ReadCallerIdentityForTests(Jeton((ClaimConstants.ObjectId, Oid)))
            .Should().Be(Oid, "c'est la forme que le serveur recoit en production");
    }

    [Fact]
    public void A_pairwise_subject_is_never_taken_for_an_object_id()
    {
        // Le coeur du defaut : NameIdentifier existe, porte le sub, et ressemble a une reponse.
        var jeton = Jeton(
            (ClaimTypes.NameIdentifier, Sub),
            ("sub", Sub),
            ("preferred_username", "quelqun@example.com"));

        McpAppFactory.ReadCallerIdentityForTests(jeton)
            .Should().BeNull("ne pas savoir qui appelle vaut mieux que le croire a tort");
    }

    [Fact]
    public void The_tenant_claim_follows_the_same_rule()
    {
        const string Tid = "10000000-0000-4000-8000-c5abc31a264b";

        McpAppFactory.ReadTenantClaimForTests(Jeton((ClaimConstants.Tid, Tid))).Should().Be(Tid);
        McpAppFactory.ReadTenantClaimForTests(Jeton((ClaimConstants.TenantId, Tid))).Should().Be(Tid);
    }

    [Fact]
    public void The_two_constants_are_not_the_same_string()
    {
        // Piege rencontre en ecrivant le correctif : ClaimConstants.Tid vaut « tid », le nom COURT.
        // L'URI, c'est ClaimConstants.TenantId. Les confondre redonne exactement le bug d'origine,
        // sans qu'aucun test ne tombe — d'ou cette verification explicite.
        ClaimConstants.Oid.Should().NotBe(ClaimConstants.ObjectId);
        ClaimConstants.Tid.Should().NotBe(ClaimConstants.TenantId);
        ClaimConstants.ObjectId.Should().StartWith("http://");
        ClaimConstants.TenantId.Should().StartWith("http://");
    }
}
