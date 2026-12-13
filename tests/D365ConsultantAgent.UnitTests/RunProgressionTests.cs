using D365ConsultantAgent.Core.Domain;
using FluentAssertions;

namespace D365ConsultantAgent.UnitTests;

/// <summary>
/// #47 — la machine à états était modélisée et <b>inerte</b>.
///
/// <para>Mesuré sur le ticket 200 le 14/08/2026 : plan approuvé, code commité, assembly déployée,
/// étapes enregistrées, checker passé, pull requests ouvertes, ticket commenté — et
/// <c>get_run_state</c> répondait toujours « Analysis ». Le journal portait la vérité, l'état du run
/// mentait, et personne ne pouvait répondre « où en est-on ? » sans le relire ligne à ligne.</para>
/// </summary>
public class RunProgressionTests
{
    [Fact]
    public void Le_chemin_traverse_les_etats_intermediaires()
    {
        // C'est tout l'objet : entre le démarrage et l'approbation G1, le run passe par AwaitingG1
        // sans qu'aucun tool ne représente ce moment. Exiger de l'appelant qu'il enchaîne les sauts
        // lui-même, c'est garantir que personne ne le fera.
        RunStateMachine.PathTo(RunState.Analysis, RunState.Implementation)
            .Should().Equal(RunState.AwaitingG1, RunState.Implementation);
    }

    [Fact]
    public void Chaque_pas_du_chemin_est_une_transition_LEGALE()
    {
        // La garantie qui compte : avancer d'un coup ne doit pas revenir à contourner la machine.
        var etat = RunState.Analysis;
        foreach (var etape in RunStateMachine.PathTo(RunState.Analysis, RunState.AwaitingG2))
        {
            RunStateMachine.CanTransition(etat, etape).Should().BeTrue($"{etat} → {etape}");
            etat = etape;
        }

        etat.Should().Be(RunState.AwaitingG2);
    }

    [Theory]
    [InlineData(RunState.Quality, RunState.Quality)]           // déjà arrivé
    [InlineData(RunState.AwaitingG2, RunState.Implementation)] // déjà plus loin
    [InlineData(RunState.Closed, RunState.Quality)]            // terminal
    public void Rien_a_faire_ne_rend_aucun_pas(RunState de, RunState vers)
    {
        RunStateMachine.PathTo(de, vers).Should().BeEmpty();
    }

    [Fact]
    public void Un_run_ESCALADE_n_avance_plus_jamais()
    {
        // Une escalade est terminale : la reprise passe par une decision humaine, pas par un tool
        // qui pousserait l'etat en douce.
        RunStateMachine.PathTo(RunState.Escalated, RunState.Implementation).Should().BeEmpty();
        RunStateMachine.PathTo(RunState.Escalated, RunState.Closed).Should().BeEmpty();
    }

    [Fact]
    public void La_cloture_reste_le_dernier_pas_et_n_est_pas_franchie_par_avance()
    {
        // G2 amène à AwaitingG2, pas à Closed : la clôture suit la promotion, qui est un acte
        // séparé (close_run_post_promotion).
        RunStateMachine.PathTo(RunState.Analysis, RunState.AwaitingG2)
            .Should().NotContain(RunState.Closed)
            .And.EndWith(RunState.AwaitingG2);
    }
}
