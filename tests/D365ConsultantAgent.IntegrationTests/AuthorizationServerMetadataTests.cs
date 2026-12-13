using System.Text.Json.Nodes;
using D365ConsultantAgent.Mcp.Tenancy;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// Le défaut du 10/08/2026 : notre métadonnée de ressource était correcte, Entra ne publie pas la
/// sienne (404 sur les deux formes RFC 8414), et Visual Studio se rabattait alors sur
/// <c>/authorize</c> chez nous — qui n'existe pas. Claude tolérait le trou, VS non.
/// </summary>
public class AuthorizationServerMetadataTests
{
    /// <summary>Le document réel d'Entra, réduit à ce qui compte ici (relevé le 10/08/2026).</summary>
    private static JsonObject EntraOpenIdConfiguration() => new()
    {
        ["issuer"] = "https://login.microsoftonline.com/72ef9307/v2.0",
        ["authorization_endpoint"] = "https://login.microsoftonline.com/72ef9307/oauth2/v2.0/authorize",
        ["token_endpoint"] = "https://login.microsoftonline.com/72ef9307/oauth2/v2.0/token",
        ["response_types_supported"] = new JsonArray("code", "id_token", "code id_token"),
        // Ni `code_challenge_methods_supported`, ni `registration_endpoint` : c'est le document tel
        // qu'Entra le rend, et c'est exactement ce qui manquait au client.
    };

    [Fact]
    public void Les_points_d_entree_viennent_de_l_autorite_jamais_de_notre_serveur()
    {
        var metadata = AuthorizationServerMetadata.Project(EntraOpenIdConfiguration(), scope: null);

        metadata["authorization_endpoint"]!.GetValue<string>()
            .Should().Be("https://login.microsoftonline.com/72ef9307/oauth2/v2.0/authorize");
        metadata["token_endpoint"]!.GetValue<string>().Should().Contain("login.microsoftonline.com");
        metadata["issuer"]!.GetValue<string>().Should().Be("https://login.microsoftonline.com/72ef9307/v2.0");
    }

    [Fact]
    public void Le_support_PKCE_est_annonce_puisque_Entra_le_supporte_sans_le_dire()
    {
        // Le coeur du correctif. La spécification MCP demande à l'autorité d'annoncer S256 ; Entra
        // l'omet tout en le supportant, et un client strict peut refuser de démarrer sur cette
        // seule absence. On le déclare donc, sur la foi d'un comportement vérifié.
        var metadata = AuthorizationServerMetadata.Project(EntraOpenIdConfiguration(), scope: null);

        metadata["code_challenge_methods_supported"]!.AsArray()
            .Select(v => v!.GetValue<string>()).Should().Contain("S256");
    }

    [Fact]
    public void Ce_que_l_autorite_declare_deja_n_est_jamais_ecrase()
    {
        // Si Microsoft se met à publier le champ, c'est SA valeur qui fait foi : combler un trou
        // est légitime, contredire l'autorité ne l'est pas.
        var document = EntraOpenIdConfiguration();
        document["code_challenge_methods_supported"] = new JsonArray("plain");

        var metadata = AuthorizationServerMetadata.Project(document, scope: null);

        metadata["code_challenge_methods_supported"]!.AsArray()
            .Select(v => v!.GetValue<string>()).Should().ContainSingle().Which.Should().Be("plain");
    }

    [Fact]
    public void Le_client_public_est_annonce_car_un_IDE_ne_peut_pas_garder_de_secret()
    {
        // La liste d'Entra ne decrit que des clients confidentiels. Un IDE de bureau y lit « je ne
        // suis pas prevu ici » et peut renoncer SANS RIEN AFFICHER — l'echec le plus couteux, celui
        // qu'on ne peut pas diagnostiquer. Constate sur Visual Studio le 10/08/2026.
        var document = EntraOpenIdConfiguration();
        document["token_endpoint_auth_methods_supported"] =
            new JsonArray("client_secret_post", "client_secret_basic");

        var metadata = AuthorizationServerMetadata.Project(document, scope: null);

        var methodes = metadata["token_endpoint_auth_methods_supported"]!.AsArray()
            .Select(v => v!.GetValue<string>()).ToList();
        methodes.Should().Contain("none", "un client public s'authentifie par PKCE, sans secret");
        methodes.Should().Contain("client_secret_post", "et ce qu'Entra declare est preserve");
    }

    [Fact]
    public void Le_client_public_n_est_pas_annonce_deux_fois()
    {
        var document = EntraOpenIdConfiguration();
        document["token_endpoint_auth_methods_supported"] = new JsonArray("none");

        var metadata = AuthorizationServerMetadata.Project(document, scope: null);

        metadata["token_endpoint_auth_methods_supported"]!.AsArray()
            .Select(v => v!.GetValue<string>()).Should().ContainSingle().Which.Should().Be("none");
    }

    [Fact]
    public void La_portee_annoncee_est_celle_de_la_metadonnee_de_ressource()
    {
        var metadata = AuthorizationServerMetadata.Project(
            EntraOpenIdConfiguration(), "api://87ac90a5/mcp:tools");

        metadata["scopes_supported"]!.AsArray()
            .Select(v => v!.GetValue<string>()).Should().ContainSingle().Which
            .Should().Be("api://87ac90a5/mcp:tools", "un scope court est refusé par Entra");
    }

    [Fact]
    public void Un_document_muet_sur_les_types_de_reponse_reste_utilisable()
    {
        var metadata = AuthorizationServerMetadata.Project(new JsonObject(), scope: null);

        metadata["response_types_supported"]!.AsArray()
            .Select(v => v!.GetValue<string>()).Should().Contain("code");
        metadata["grant_types_supported"]!.AsArray()
            .Select(v => v!.GetValue<string>()).Should().Contain("authorization_code");
    }

    [Fact]
    public void L_adresse_de_decouverte_suit_la_forme_acceptee_par_Microsoft()
    {
        // Mesuré le 10/08/2026 : la forme RFC 8414 (insérer .well-known avant le chemin du tenant)
        // rend 404 chez Entra ; seule celle-ci répond.
        AuthorizationServerMetadata.OpenIdConfigurationUri("https://login.microsoftonline.com/72ef9307/v2.0/")
            .ToString().Should().Be("https://login.microsoftonline.com/72ef9307/v2.0/.well-known/openid-configuration");
    }
}
