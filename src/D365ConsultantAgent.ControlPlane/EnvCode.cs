using System.Globalization;
using System.Text;

namespace D365ConsultantAgent.ControlPlane;

/// <summary>
/// Normalise le **code d'env** porté dans l'URL de connecteur (F-1002, ADR-015). Un code propre et
/// non ambigu : minuscules, seulement <c>[a-z0-9-]</c>, accents retirés, séparateurs compactés.
/// Ainsi « Prod Client A » et « prod-client-a » désignent le même env — pas d'URL ambiguë.
/// </summary>
public static class EnvCode
{
    public static string Normalize(string raw)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(raw);

        // Retire les diacritiques (é → e), passe en minuscules.
        var decomposed = raw.Trim().ToLowerInvariant().Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var c in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(c) == UnicodeCategory.NonSpacingMark)
            {
                continue;
            }

            sb.Append(char.IsAsciiLetterOrDigit(c) ? c : '-');
        }

        // Compacte les tirets et enlève ceux de bord.
        var collapsed = string.Join('-', sb.ToString().Split('-', StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length == 0)
        {
            throw new ArgumentException($"'{raw}' ne donne aucun code d'env valide (attendu [a-z0-9-]).", nameof(raw));
        }

        return collapsed;
    }
}
