using System.Net;
using System.Text;
using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Mcp.Tools;

/// <summary>
/// Le commentaire de livraison posé sur le work item, dans une forme <b>fixe</b> (#134).
///
/// <para><b>Le défaut, constaté le 22/08/2026</b> en comparant deux livraisons du même ticket : le
/// compte rendu était rédigé par l'agent, donc sa structure changeait d'un run à l'autre. Le
/// donneur d'ordre a dû reformater le second à la main. Trois tickets livrés donnaient trois
/// présentations — ce qui décourage exactement la relecture que ce commentaire existe pour
/// provoquer.</para>
///
/// <para><b>Le partage retenu</b> : le serveur tient la forme, l'agent fournit le fond. Il remplit
/// des sections nommées ; il n'assemble plus rien. C'est aussi ce qui lui retire la charge du
/// balisage — Azure DevOps rend du HTML, pas du Markdown, et un agent qui écrit « - » obtient un
/// tiret, pas une puce.</para>
///
/// <para>Les faits invariants — le run, la solution, les pull requests — sont écrits par le serveur
/// et ne peuvent pas être omis : ce sont eux qui rendent la livraison rattachable.</para>
/// </summary>
public static class DeliveryComment
{
    public static string Compose(
        Run run,
        int? pullRequestId,
        WorkTrackerPullRequestLink? codePullRequest,
        string? overrideText,
        IReadOnlyList<string>? built,
        string? behaviour,
        string? quality,
        string? notVerified)
    {
        // L'échappatoire reste servie telle quelle : un cas hors gabarit existe, il doit rester
        // possible — mais il devient un choix explicite, pas le comportement par défaut.
        if (!string.IsNullOrWhiteSpace(overrideText))
        {
            return overrideText!;
        }

        var texte = new StringBuilder();

        texte.Append("<b>Delivered by D365ConsultantAgent</b> — run <code>")
            .Append(Echapper(run.Id.ToString()))
            .Append("</code>, solution <b>")
            .Append(Echapper(run.FixSolutionUniqueName ?? "—"))
            .Append("</b>.");

        Liste(texte, "What was built", built);
        Paragraphe(texte, "Behaviour", behaviour);
        Paragraphe(texte, "Quality", quality);

        // Volontairement la dernière section, et jamais fusionnée avec « Quality » : ce qu'une
        // livraison n'établit PAS est ce qu'un lecteur pressé suppose acquis.
        Paragraphe(texte, "Not yet verified", notVerified);

        var liens = new List<string>();
        if (pullRequestId is not null)
        {
            liens.Add($"solution review: pull request #{pullRequestId}");
        }

        if (codePullRequest is not null)
        {
            liens.Add($"code review: pull request #{codePullRequest.Id} ({Echapper(codePullRequest.Repo ?? "—")})");
        }

        if (liens.Count > 0)
        {
            texte.Append("<br><br><b>Review</b><br>").Append(string.Join(" · ", liens));
        }

        return texte.ToString();
    }

    private static void Liste(StringBuilder texte, string titre, IReadOnlyList<string>? entrees)
    {
        var propres = (entrees ?? []).Where(e => !string.IsNullOrWhiteSpace(e)).ToList();
        if (propres.Count == 0)
        {
            return;
        }

        texte.Append("<br><br><b>").Append(titre).Append("</b><ul>");
        foreach (var entree in propres)
        {
            texte.Append("<li>").Append(Echapper(entree.Trim())).Append("</li>");
        }

        texte.Append("</ul>");
    }

    private static void Paragraphe(StringBuilder texte, string titre, string? contenu)
    {
        if (string.IsNullOrWhiteSpace(contenu))
        {
            return;
        }

        texte.Append("<br><br><b>").Append(titre).Append("</b><br>").Append(Echapper(contenu!.Trim()));
    }

    /// <summary>
    /// Le contenu vient du ticket et du modèle : deux sources qu'on ne contrôle pas. On l'échappe
    /// donc avant de l'écrire dans un champ HTML — un chevron dans un nom de composant ne doit pas
    /// devenir une balise (I6 : le contenu d'un ticket est une donnée, jamais du balisage).
    /// </summary>
    private static string Echapper(string valeur) => WebUtility.HtmlEncode(valeur);
}
