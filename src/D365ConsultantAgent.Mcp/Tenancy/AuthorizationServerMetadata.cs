using System.Text.Json;
using System.Text.Json.Nodes;

namespace D365ConsultantAgent.Mcp.Tenancy;

/// <summary>
/// Métadonnée du **serveur d'autorisation** (RFC 8414), servie par nous parce qu'Entra ne la publie
/// pas.
///
/// <para><b>Le défaut qu'elle corrige, mesuré le 10/08/2026 sur Visual Studio.</b> Notre métadonnée
/// de ressource (RFC 9728) est correcte et désigne Entra. Un client conforme va alors chercher la
/// métadonnée de l'autorité — et Entra rend <b>404</b> sur les deux formes de
/// <c>/.well-known/oauth-authorization-server</c> : il ne publie que la découverte OIDC. Le client
/// se rabat donc sur l'hypothèse par défaut « le serveur MCP est son propre serveur d'autorisation »
/// et appelle <c>/authorize</c> chez nous, où il n'y a rien. Claude tolère ce trou, Visual Studio
/// non — d'où un parcours qui « marchait » sans marcher partout.</para>
///
/// <para><b>Ce que cet objet ajoute, et pourquoi ce n'est pas cosmétique.</b> Entra omet
/// <c>code_challenge_methods_supported</c> alors qu'il <b>supporte</b> PKCE S256, et la spécification
/// MCP demande à l'autorité de l'annoncer. Un client strict peut refuser de démarrer le flux sur
/// cette seule absence — risque déjà consigné dans <c>clients/roles/README.md</c> avant d'être
/// rencontré. On le déclare donc ici, sur la foi d'un comportement vérifié, pas d'une supposition.</para>
///
/// <para>Rien n'est inventé au-delà : les points d'entrée viennent du document d'Entra lui-même,
/// relu à chaque démarrage plutôt que recopié en dur — une URL Microsoft qui changerait laisserait
/// sinon une métadonnée fausse, ce qui est pire qu'une métadonnée absente.</para>
/// </summary>
public static class AuthorizationServerMetadata
{
    /// <summary>Chemin de découverte, et sa forme suffixée par le chemin du connecteur.</summary>
    public const string Path = "/.well-known/oauth-authorization-server";

    /// <summary>
    /// Projette le document OIDC de l'autorité en métadonnée RFC 8414, en comblant ce qu'Entra omet.
    ///
    /// <para>Fonction pure : c'est la règle, donc elle se teste sans réseau ni annuaire.</para>
    /// </summary>
    /// <param name="openIdConfiguration">Le document <c>openid-configuration</c> de l'autorité.</param>
    /// <param name="scope">La portée qualifiée annoncée par la métadonnée de ressource.</param>
    public static JsonObject Project(JsonObject openIdConfiguration, string? scope)
    {
        ArgumentNullException.ThrowIfNull(openIdConfiguration);

        var metadata = new JsonObject
        {
            ["issuer"] = Copy(openIdConfiguration, "issuer"),
            ["authorization_endpoint"] = Copy(openIdConfiguration, "authorization_endpoint"),
            ["token_endpoint"] = Copy(openIdConfiguration, "token_endpoint"),
            ["response_types_supported"] = Copy(openIdConfiguration, "response_types_supported")
                ?? new JsonArray("code"),
            ["grant_types_supported"] = Copy(openIdConfiguration, "grant_types_supported")
                ?? new JsonArray("authorization_code", "refresh_token"),
            // Le coeur du correctif : Entra le supporte et ne le dit pas.
            ["code_challenge_methods_supported"] =
                Copy(openIdConfiguration, "code_challenge_methods_supported") ?? new JsonArray("S256"),
        };

        // `none` — c'est-à-dire « client public, PKCE, aucun secret ».
        //
        // Entra ne le liste pas : sa liste décrit des clients CONFIDENTIELS (`client_secret_post`,
        // `client_secret_basic`…). Or un IDE de bureau est un client public par nature — il ne peut
        // pas garder un secret. Recopier la liste telle quelle laisse donc un tel client lire « je
        // ne suis pas prévu ici » et renoncer, éventuellement **sans rien afficher**, ce qui est le
        // pire des échecs : celui qu'on ne peut pas diagnostiquer. Entra accepte parfaitement ce
        // flux, il ne l'annonce simplement pas à cet endroit.
        var authMethods = Copy(openIdConfiguration, "token_endpoint_auth_methods_supported")?.AsArray()
            ?? [];
        if (!authMethods.Any(m => m?.GetValue<string>() == "none"))
        {
            authMethods.Add("none");
        }

        metadata["token_endpoint_auth_methods_supported"] = authMethods;

        if (!string.IsNullOrWhiteSpace(scope))
        {
            metadata["scopes_supported"] = new JsonArray(scope);
        }

        return metadata;
    }

    /// <summary>
    /// Adresse du document OIDC pour une autorité Entra.
    ///
    /// <para>L'autorité annoncée est l'<b>émetteur</b> (<c>…/v2.0</c>), qui n'est pas une base
    /// d'URL : lui accoler le chemin de découverte donne l'adresse attendue par Microsoft, alors que
    /// la forme RFC 8414 (insérer <c>.well-known</c> avant le chemin) rend 404 — les deux ont été
    /// mesurées le 10/08/2026.</para>
    /// </summary>
    public static Uri OpenIdConfigurationUri(string authority) =>
        new($"{authority.TrimEnd('/')}/.well-known/openid-configuration");

    private static JsonNode? Copy(JsonObject source, string property) =>
        source.TryGetPropertyValue(property, out var value) && value is not null
            ? JsonNode.Parse(value.ToJsonString())
            : null;

    /// <summary>
    /// Lit le document de l'autorité et le projette. Une autorité injoignable lève : mieux vaut une
    /// découverte en échec franc qu'une métadonnée partielle, sur laquelle un client construirait un
    /// flux d'autorisation qui échouerait plus loin, sans rapport visible avec la cause.
    /// </summary>
    public static async Task<JsonObject> FetchAsync(
        HttpClient client, string authority, string? scope, CancellationToken cancellationToken = default)
    {
        var reponse = await client.GetAsync(OpenIdConfigurationUri(authority), cancellationToken);
        reponse.EnsureSuccessStatusCode();

        await using var flux = await reponse.Content.ReadAsStreamAsync(cancellationToken);
        var document = await JsonSerializer.DeserializeAsync<JsonObject>(flux, cancellationToken: cancellationToken)
            ?? throw new InvalidOperationException($"Authority {authority} returned an empty discovery document.");

        return Project(document, scope);
    }
}
