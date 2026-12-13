using System.Security.Claims;
using D365ConsultantAgent.AdminApi;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// Le menu compte de la console affiche l'utilisateur connecté. Il le lit dans `/api/me`, qui le
/// dérive du principal Easy Auth — et Easy Auth ne garantit aucun claim en particulier : selon le
/// type de compte (membre, invité, application), l'un ou l'autre manque. Ces tests couvrent les
/// replis, et surtout la règle qui compte : <b>on n'invente jamais d'identité</b>. Un menu sans
/// nom se dégrade proprement ; un nom fabriqué induit en erreur sur qui agit.
/// </summary>
public class ConsoleAccountTests
{
    private static ClaimsPrincipal User(params (string Type, string Value)[] claims) =>
        new(new ClaimsIdentity(claims.Select(c => new Claim(c.Type, c.Value)), "EasyAuth"));

    [Fact]
    public void A_member_account_yields_its_display_name_and_address()
    {
        var (name, email) = AdminApiFactory.DescribeCaller(User(
            ("name", "Alex Example"),
            ("preferred_username", "alex@contoso.example")));

        name.Should().Be("Alex Example");
        email.Should().Be("alex@contoso.example");
    }

    [Fact]
    public void A_guest_account_without_preferred_username_falls_back_to_its_email_claim()
    {
        // Cas réel : l'admin d'ESN invité dans l'annuaire de l'éditeur. Son jeton porte `emails`
        // (pluriel) et pas `preferred_username` — c'est exactement le profil qui hérite du menu.
        var (name, email) = AdminApiFactory.DescribeCaller(User(
            ("name", "Admin ESN"),
            ("emails", "admin@esn.example")));

        name.Should().Be("Admin ESN");
        email.Should().Be("admin@esn.example");
    }

    [Fact]
    public void A_name_identical_to_the_address_is_not_shown_twice()
    {
        // Entra remplit souvent `name` avec l'UPN. Afficher la même chaîne sur deux lignes donne
        // un menu qui a l'air cassé.
        var (name, email) = AdminApiFactory.DescribeCaller(User(
            ("name", "consultant@esn.example"),
            ("preferred_username", "CONSULTANT@esn.example")));

        name.Should().BeNull("the same string on two lines reads as a bug, not as information");
        email.Should().Be("CONSULTANT@esn.example");
    }

    [Fact]
    public void An_identity_without_any_readable_claim_yields_nothing_rather_than_an_oid()
    {
        // Un principal d'application n'a ni nom ni adresse. L'`oid` brut ne veut rien dire pour un
        // humain : la console préfère n'afficher que le rôle plutôt qu'un GUID présenté comme une
        // identité.
        var (name, email) = AdminApiFactory.DescribeCaller(User(
            ("oid", "10000000-0000-4000-8000-8533432e5221"),
            ("roles", "D365ConsultantAgent.Admin")));

        name.Should().BeNull();
        email.Should().BeNull();
    }

    [Fact]
    public void Blank_claims_are_treated_as_absent()
    {
        var (name, email) = AdminApiFactory.DescribeCaller(User(
            ("name", "   "),
            ("preferred_username", ""),
            ("email", "reel@contoso.example")));

        name.Should().BeNull("a claim full of spaces is not a name");
        email.Should().Be("reel@contoso.example");
    }
}
