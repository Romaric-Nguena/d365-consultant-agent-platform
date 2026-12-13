using System.Text.RegularExpressions;

namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Le nom unique d'une application model-driven (L10a).
///
/// <para><b>Pourquoi une règle à part.</b> Dataverse n'accepte ici que des lettres et des chiffres
/// ASCII, et <b>préfixe</b> le nom de l'éditeur de la solution à la création (vérifié sur Learn le
/// 16/08/2026). Un « Suivi des dossiers » ou un « suivi-dossiers » est donc refusé — mais refusé
/// <b>à l'écriture</b>, c'est-à-dire après l'approbation du plan. Or un refus qui survient après une
/// gate invalide le plan approuvé : le consultant doit refaire approuver ce qu'il avait déjà fait
/// valider. Autant le dire avant.</para>
///
/// <para>Même raisonnement que les conventions de nommage des colonnes, que
/// <c>get_client_profile</c> rend justement pour qu'on ne les découvre pas au refus.</para>
/// </summary>
public static class AppUniqueName
{
    private static readonly Regex Forme = new("^[A-Za-z][A-Za-z0-9]{1,63}$", RegexOptions.Compiled);

    /// <summary>Le motif d'un refus, ou <c>null</c> quand le nom est acceptable.</summary>
    public static string? Refusal(string? uniqueName)
    {
        var nom = uniqueName?.Trim() ?? string.Empty;
        if (nom.Length == 0)
        {
            return "The app's unique name is empty. Expected: ASCII letters and digits, starting "
                + "with a letter (e.g. CaseTracking).";
        }

        return Forme.IsMatch(nom)
            ? null
            : $"'{nom}' is not a valid unique name for an app: Dataverse only accepts ASCII letters "
                + "and digits, starting with a letter — no space, no accent, no dash (e.g. CaseTracking). "
                + "The publisher prefix is added by the platform, do not write it.";
    }

    /// <summary>
    /// Une proposition raisonnable à partir du nom d'affichage : accents retirés, ponctuation
    /// retirée, casse conservée. Sert à <b>suggérer</b>, jamais à corriger en silence — renommer
    /// l'application d'un client sans le lui dire serait pire que la refuser.
    /// </summary>
    public static string? Suggest(string? displayName)
    {
        if (string.IsNullOrWhiteSpace(displayName))
        {
            return null;
        }

        var sansAccents = string.Concat(displayName.Normalize(System.Text.NormalizationForm.FormD)
            .Where(c => System.Globalization.CharUnicodeInfo.GetUnicodeCategory(c)
                != System.Globalization.UnicodeCategory.NonSpacingMark));

        var propre = string.Concat(sansAccents.Where(char.IsLetterOrDigit));
        if (propre.Length == 0)
        {
            return null;
        }

        if (!char.IsLetter(propre[0]))
        {
            propre = "App" + propre;
        }

        return propre.Length > 64 ? propre[..64] : propre;
    }
}
