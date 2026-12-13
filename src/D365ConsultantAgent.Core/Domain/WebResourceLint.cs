using System.Text.RegularExpressions;

namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Coded lint of JavaScript web resources (F-204c, proposition #10): patterns Microsoft
/// documents as unsupported or deprecated are refused at write time, before anything reaches
/// Dataverse. Complements the Solution Checker (F-107), which stays the delivery quality gate.
/// Sources verified on Microsoft Learn (supported customizations, avoid window.top,
/// client scripting best practices — docs/ARCHITECTURE.md).
/// </summary>
public static class WebResourceLint
{
    private const string DomRemedy = "DOM access is unsupported client scripting — use the Xrm client API and form controls";

    private static readonly (Regex Pattern, string Rule, string Remedy)[] Forbidden =
    [
        (new Regex(@"window\s*\.\s*top\b", RegexOptions.Compiled), "window.top",
            "unsupported — breaks with platform updates (Learn: avoid using window.top)"),
        (new Regex(@"\bdocument\s*\.", RegexOptions.Compiled), "document. (DOM access)", DomRemedy),
        (new Regex(@"\bquerySelector(All)?\s*\(", RegexOptions.Compiled), "querySelector (DOM access)", DomRemedy),
        (new Regex(@"\bgetElementById\s*\(", RegexOptions.Compiled), "getElementById (DOM access)", DomRemedy),
        (new Regex(@"\bXrm\s*\.\s*Page\b", RegexOptions.Compiled), "Xrm.Page",
            "deprecated — use the executionContext / formContext passed to the handler"),
        // La regle vise le `alert()` GLOBAL, jamais une methode qui porte ce nom. Sans le prefixe
        // negatif, `self.alert(...)` declenche — vecu le 26/08/2026 sur le ticket 211 : neuf faux
        // positifs d'un coup, contre un helper prive dont le corps entier etait precisement
        // `Xrm.Navigation.openAlertDialog(...)`, c'est-a-dire l'API que la regle recommande. Le
        // consultant a du renommer son helper pour contenter notre scanner, sans rien changer au
        // comportement (#159).
        (new Regex(@"(?<![.\w$])alert\s*\(", RegexOptions.Compiled), "alert(",
            "use Xrm.Navigation.openAlertDialog"),
    ];

    /// <summary>Returns every violation (rule + 1-based line) found in the script.</summary>
    public static IReadOnlyList<WebResourceLintViolation> Analyze(string javascript)
    {
        var violations = new List<WebResourceLintViolation>();
        var lines = SansCommentaires(javascript).Replace("\r\n", "\n").Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            foreach (var (pattern, rule, remedy) in Forbidden)
            {
                if (pattern.IsMatch(lines[i]))
                {
                    violations.Add(new WebResourceLintViolation(rule, i + 1, remedy));
                }
            }
        }

        return violations;
    }

    /// <summary>
    /// Blanks out comments before the patterns are matched, keeping every newline so the reported
    /// line numbers still point at the original file.
    ///
    /// <para><b>Pourquoi (#150).</b> Le 25/08/2026, <c>upsert_webresource</c> a refusé un script sur
    /// <c>window.top</c> ligne 13 — et cette ligne était le commentaire que <c>scaffold_webresource</c>
    /// venait d'écrire pour <b>mettre en garde</b> contre <c>window.top</c>. Le produit refusait le
    /// conseil qu'il donnait lui-même, et aucun accès au DOM n'existait dans le code. Reformuler le
    /// gabarit n'aurait fait que déplacer le problème : un scanner qui lit les commentaires produira
    /// des faux positifs éternellement, et le premier réflexe d'un consultant est justement d'écrire
    /// « ne pas faire ceci » à côté du code.</para>
    ///
    /// <para>Les littéraux de chaîne sont suivis pour la même raison : <c>"http://x"</c> ne doit pas
    /// être pris pour le début d'un commentaire.</para>
    /// </summary>
    internal static string SansCommentaires(string javascript)
    {
        var sortie = new System.Text.StringBuilder(javascript.Length);
        var dansLigne = false;
        var dansBloc = false;
        char? delimiteur = null;   // ' " ou ` quand on est dans une chaîne

        for (var i = 0; i < javascript.Length; i++)
        {
            var c = javascript[i];
            var suivant = i + 1 < javascript.Length ? javascript[i + 1] : '\0';

            if (dansLigne)
            {
                if (c == '\n') { dansLigne = false; sortie.Append(c); }
                else { sortie.Append(' '); }
                continue;
            }

            if (dansBloc)
            {
                if (c == '*' && suivant == '/') { dansBloc = false; sortie.Append("  "); i++; }
                else { sortie.Append(c == '\n' ? c : ' '); }
                continue;
            }

            if (delimiteur is not null)
            {
                sortie.Append(c);
                if (c == '\\' && suivant != '\0') { sortie.Append(suivant); i++; }
                else if (c == delimiteur) { delimiteur = null; }
                continue;
            }

            if (c == '/' && suivant == '/') { dansLigne = true; sortie.Append("  "); i++; continue; }
            if (c == '/' && suivant == '*') { dansBloc = true; sortie.Append("  "); i++; continue; }
            if (c is '\'' or '"' or '`') { delimiteur = c; }
            sortie.Append(c);
        }

        return sortie.ToString();
    }
}

/// <summary>A single forbidden pattern occurrence (1-based line).</summary>
public sealed record WebResourceLintViolation(string Rule, int Line, string Remedy);

/// <summary>Raised when a web resource carries Microsoft-unsupported patterns (blocking warning).</summary>
public sealed class WebResourceLintException : InvalidOperationException
{
    public WebResourceLintException(string name, IReadOnlyList<WebResourceLintViolation> violations)
        : base($"Web resource '{name}' refused: {violations.Count} unsupported pattern(s) — " +
               string.Join("; ", violations.Select(v => $"line {v.Line}: {v.Rule} ({v.Remedy})")) +
               ". These patterns break with platform updates (Microsoft Learn: supported customizations).")
    {
        Violations = violations;
    }

    public IReadOnlyList<WebResourceLintViolation> Violations { get; }
}
