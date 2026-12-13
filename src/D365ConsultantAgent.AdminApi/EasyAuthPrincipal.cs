using System.Security.Claims;
using System.Text;
using System.Text.Json;

namespace D365ConsultantAgent.AdminApi;

/// <summary>
/// Rôles applicatifs de la console (ADR-006). Un utilisateur sans rôle n'a accès à rien : le
/// défaut est le refus, jamais la permission.
/// </summary>
public static class ConsoleRoles
{
    /// <summary>Éditeur de la solution : traverse le cadrage par ESN.</summary>
    public const string D365ConsultantAgentAdmin = "D365ConsultantAgent.Admin";

    /// <summary>Administrateur d'une ESN : onboarde et gère les clients de son ESN.</summary>
    public const string EsnAdmin = "Esn.Admin";

    /// <summary>Consultant : lecture seule (runs, verrous, usage).</summary>
    public const string EsnConsultant = "Esn.Consultant";

    public static readonly string[] All = [D365ConsultantAgentAdmin, EsnAdmin, EsnConsultant];

    /// <summary>Politique de lecture : n'importe quel rôle connu.</summary>
    public const string ReadPolicy = "ConsoleRead";

    /// <summary>
    /// Politique d'administration : onboarder, suspendre, créer un éditeur, changer une connexion.
    /// Un consultant ne doit pas pouvoir couper l'outil de production d'un client.
    /// </summary>
    public const string AdminPolicy = "ConsoleAdmin";
}

/// <summary>
/// Traduit le principal injecté par Easy Auth (<c>X-MS-CLIENT-PRINCIPAL</c>) en
/// <see cref="ClaimsPrincipal"/>. Easy Auth a **déjà validé** le jeton en amont : on ne revalide
/// pas de signature ici, on lit les revendications qu'il transmet — d'où l'importance de ne
/// jamais exposer cette application sans Easy Auth devant.
/// </summary>
public static class EasyAuthPrincipal
{
    public const string HeaderName = "X-MS-CLIENT-PRINCIPAL";
    public const string AuthenticationScheme = "EasyAuth";

    /// <summary>
    /// Reconstruit le principal depuis l'en-tête. Retourne <c>null</c> si l'en-tête est absent ou
    /// illisible — l'appelant est alors traité comme anonyme (refus), jamais comme autorisé.
    /// </summary>
    public static ClaimsPrincipal? FromHeader(string? headerValue)
    {
        if (string.IsNullOrWhiteSpace(headerValue))
        {
            return null;
        }

        try
        {
            var json = Encoding.UTF8.GetString(Convert.FromBase64String(headerValue));
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;

            if (!root.TryGetProperty("claims", out var claimsElement) || claimsElement.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var roleClaimType = root.TryGetProperty("auth_typ", out _) && root.TryGetProperty("typ", out var typ)
                ? typ.GetString() ?? ClaimTypes.Role
                : ClaimTypes.Role;

            var claims = new List<Claim>();
            foreach (var claim in claimsElement.EnumerateArray())
            {
                var type = claim.TryGetProperty("typ", out var t) ? t.GetString() : null;
                var value = claim.TryGetProperty("val", out var v) ? v.GetString() : null;
                if (type is null || value is null)
                {
                    continue;
                }

                // Entra émet les rôles sous « roles » ; ClaimsPrincipal.IsInRole attend le type
                // long. On mappe les deux pour que la politique fonctionne quelle que soit la forme.
                if (type is "roles" or "role" || type == roleClaimType)
                {
                    claims.Add(new Claim(ClaimTypes.Role, value));
                }

                claims.Add(new Claim(type, value));
            }

            var identity = new ClaimsIdentity(claims, AuthenticationScheme, ClaimTypes.Name, ClaimTypes.Role);
            return new ClaimsPrincipal(identity);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            // En-tête illisible = appelant anonyme. On ne devine jamais une identité.
            return null;
        }
    }
}
