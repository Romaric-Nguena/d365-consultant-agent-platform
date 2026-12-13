using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;
using D365ConsultantAgent.Mcp.Tools;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// #134 — la forme du commentaire de livraison appartient au SERVEUR, pas a l'agent. Deux
/// livraisons du meme ticket donnaient deux structures ; le donneur d'ordre a du reformater la
/// seconde a la main.
/// </summary>
public class DeliveryCommentTests
{
    [Fact]
    public void Le_commentaire_de_livraison_a_une_forme_FIXE()
    {
        // #134 : deux livraisons du même ticket donnaient deux structures, parce que l'agent
        // rédigeait le compte rendu. Le serveur tient la forme, l'agent fournit le fond.
        var run = new Run { WorkItemId = "209", FixSolutionUniqueName = "FIX_FFM_209" };

        var html = DeliveryComment.Compose(
            run, 34, new WorkTrackerPullRequestLink(35, "SourceCode"),
            overrideText: null,
            built: ["Table Expense Category", "Lookup on the expense line"],
            behaviour: "Selecting a category shows its cap.",
            quality: "Checker pass, non-blocking.",
            notVerified: "The script has never executed against a real record.");

        html.Should().Contain("FIX_FFM_209")
            .And.Contain("<b>What was built</b>")
            .And.Contain("<li>Table Expense Category</li>")
            .And.Contain("<b>Not yet verified</b>")
            .And.Contain("pull request #34")
            .And.Contain("pull request #35");
    }

    [Fact]
    public void Une_section_vide_ne_laisse_pas_un_titre_orphelin()
    {
        var run = new Run { WorkItemId = "209", FixSolutionUniqueName = "FIX" };

        var html = DeliveryComment.Compose(
            run, null, null, null, built: ["Une chose"], behaviour: null, quality: "  ", notVerified: null);

        html.Should().Contain("<b>What was built</b>")
            .And.NotContain("Behaviour")
            .And.NotContain("Quality")
            .And.NotContain("Review", "aucune revue n'a été ouverte");
    }

    [Fact]
    public void Le_contenu_du_ticket_est_ECHAPPE_avant_d_entrer_dans_du_HTML()
    {
        // I6 : le contenu d'un ticket est une donnée, jamais du balisage. Un chevron dans un nom de
        // composant ne doit pas devenir une balise dans le champ History d'Azure DevOps.
        var run = new Run { WorkItemId = "209", FixSolutionUniqueName = "FIX" };

        var html = DeliveryComment.Compose(
            run, null, null, null, built: ["<script>alert(1)</script>"], null, null, null);

        html.Should().NotContain("<script>").And.Contain("&lt;script&gt;");
    }

    [Fact]
    public void L_echappatoire_rend_le_texte_tel_quel()
    {
        var run = new Run { WorkItemId = "209", FixSolutionUniqueName = "FIX" };

        var html = DeliveryComment.Compose(
            run, 34, null, overrideText: "Texte libre.", built: ["ignoré"], null, null, null);

        html.Should().Be("Texte libre.");
    }
}
