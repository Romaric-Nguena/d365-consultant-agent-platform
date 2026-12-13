namespace D365ConsultantAgent.Dataverse;

/// <summary>
/// Builds ServiceClient connection strings for the two supported authentication modes.
/// Values are quoted so secrets containing separators cannot break out of their field.
/// </summary>
public static class DataverseConnectionStringBuilder
{
    /// <summary>
    /// Well-known Microsoft public client id for Dataverse samples/tools (not a secret),
    /// used for OAuth username/password when the client has no app registration.
    /// </summary>
    public const string DefaultPublicClientId = "51f81489-12ee-4a9e-aaae-a2591f45987d";

    public const string DefaultRedirectUri = "app://58145B91-0C36-4500-8554-080854F2AC97";

    public static string Build(DataverseConnectionOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Url))
        {
            throw new ArgumentException("Dataverse:Url is required.", nameof(options));
        }

        return options.AuthMode switch
        {
            DataverseAuthMode.ClientSecret => BuildClientSecret(options),
            DataverseAuthMode.UsernamePassword => BuildUsernamePassword(options),
            _ => throw new ArgumentException($"Unknown Dataverse auth mode '{options.AuthMode}'.", nameof(options)),
        };
    }

    private static string BuildClientSecret(DataverseConnectionOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.ClientId) || string.IsNullOrWhiteSpace(options.ClientSecret))
        {
            throw new ArgumentException(
                "Dataverse:ClientId and Dataverse:ClientSecret are required in ClientSecret mode.", nameof(options));
        }

        // RequireNewInstance=true est OBLIGATOIRE en multi-tenant (F-701) : sans lui, ServiceClient
        // réutilise une connexion de son cache statique de processus et peut renvoyer la connexion
        // d'un AUTRE environnement — fuite croisée observée (le gateway d'un tenant répondait avec
        // l'org d'un autre). Le pooling voulu est assuré par notre DataverseGatewayCache, pas par
        // le cache interne de la lib.
        return $"AuthType=ClientSecret;Url={Quote(options.Url)};ClientId={Quote(options.ClientId)};" +
               $"ClientSecret={Quote(options.ClientSecret)};RequireNewInstance=true";
    }

    private static string BuildUsernamePassword(DataverseConnectionOptions options)
    {
        if (string.IsNullOrWhiteSpace(options.Username) || string.IsNullOrWhiteSpace(options.Password))
        {
            throw new ArgumentException(
                "Dataverse:Username and Dataverse:Password are required in UsernamePassword mode.", nameof(options));
        }

        var clientId = string.IsNullOrWhiteSpace(options.ClientId) ? DefaultPublicClientId : options.ClientId;
        var redirectUri = string.IsNullOrWhiteSpace(options.RedirectUri) ? DefaultRedirectUri : options.RedirectUri;

        return $"AuthType=OAuth;Url={Quote(options.Url)};Username={Quote(options.Username)};" +
               $"Password={Quote(options.Password)};ClientId={Quote(clientId)};" +
               $"RedirectUri={Quote(redirectUri)};LoginPrompt=Never;RequireNewInstance=true";
    }

    private static string Quote(string value)
    {
        if (value.Contains('\'') || value.Contains(';') || value.Contains('=') || value.StartsWith(' ') || value.EndsWith(' '))
        {
            // ServiceClient connection strings accept single-quoted values; embedded quotes are doubled.
            return $"'{value.Replace("'", "''")}'";
        }

        return value;
    }
}
