using D365ConsultantAgent.Mcp.Tools;
using FluentAssertions;

namespace D365ConsultantAgent.IntegrationTests;

/// <summary>
/// #103 — un tool livré reste invisible pour les agents déjà connectés, et rien ne le dit.
///
/// <para>Vécu le 15/08/2026 : <c>create_work_item</c> était déployé et en ligne, absent du catalogue
/// de la session en cours. Un client MCP liste les outils une fois, à la connexion, et ne les relit
/// jamais ; notre transport étant sans état, le serveur ne peut pas non plus le notifier. La seule
/// parade est de rendre l'écart <b>observable</b> — et pour cela, le compte annoncé doit être
/// exact.</para>
/// </summary>
public class ToolSurfaceCountTests
{
    [Fact]
    public void Le_compte_annonce_correspond_aux_tools_reellement_declares()
    {
        ToolSurface.AllNames.Should().Contain("get_server_info")
            .And.Contain("create_work_item", "livré le 15/08, c'est le cas qui a rendu le defaut visible")
            .And.Contain("capture_solution", "livré le 15/08 également");

        ToolSurface.CountFor(hasGit: true).Should().Be(ToolSurface.AllNames.Count);
    }

    [Fact]
    public void Sans_git_le_compte_retire_EXACTEMENT_les_tools_masques()
    {
        // Sinon l'hôte annoncerait un écart permanent, et l'avertissement deviendrait du bruit
        // qu'on apprend à ignorer — le défaut que #101 a coûté ce matin.
        var avecGit = ToolSurface.CountFor(hasGit: true);
        var sansGit = ToolSurface.CountFor(hasGit: false);

        (avecGit - sansGit).Should().Be(
            LocalWorkToolGate.ToolNames.Count(n => ToolSurface.AllNames.Contains(n)),
            "le compte doit suivre la meme regle que le filtre de tools/list");
    }

    [Fact]
    public void La_liste_masquee_ne_nomme_que_des_tools_qui_existent()
    {
        // Un nom gate qui n'existerait plus fausserait le compte en silence, dans le sens le plus
        // trompeur : l'hote annoncerait MOINS que ce qu'il expose, et l'agent se reconnecterait
        // pour rien.
        LocalWorkToolGate.ToolNames.Should().OnlyContain(n => ToolSurface.AllNames.Contains(n));
    }
}
