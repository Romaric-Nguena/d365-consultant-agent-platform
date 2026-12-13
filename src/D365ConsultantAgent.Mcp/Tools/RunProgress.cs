using D365ConsultantAgent.Core.Abstractions;
using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Mcp.Tools;

/// <summary>
/// Fait avancer l'état d'un run sur les événements qui le portent déjà (#47).
///
/// <para><b>Le défaut.</b> La machine à états était modélisée et <b>inerte</b> :
/// <c>TransitionAsync</c> n'était appelé que par la clôture et par l'escalade. Un run planifié,
/// approuvé, implémenté, contrôlé, livré et commenté affichait donc encore « Analysis » — mesuré sur
/// le ticket 200 le 14/08/2026, du plan approuvé jusqu'aux pull requests ouvertes. Le journal
/// portait la vérité, l'état du run mentait, et l'écran Suivi de la console avec lui.</para>
///
/// <para><b>Pourquoi c'est ici et pas dans le service.</b> L'avancement suit des <b>événements
/// métier</b> — une approbation, un contrôle qualité — que seuls les tools connaissent. Le service
/// de cycle de vie, lui, n'a jamais qu'un ordre isolé à exécuter.</para>
///
/// <para><b>Une observation, jamais une barrière.</b> Un échec d'avancement est avalé : il ne doit
/// pas faire perdre une approbation ni un rapport de contrôle. C'est la leçon de #98 — ce qui peut
/// être refusé ne doit jamais voyager avec ce qui compte.</para>
/// </summary>
internal static class RunProgress
{
    /// <summary>
    /// Amène le run jusqu'à <paramref name="target"/> en franchissant les états intermédiaires.
    /// Ne fait rien si le run y est déjà, l'a dépassé, ou est escaladé.
    /// </summary>
    public static async Task AdvanceAsync(
        IRunLifecycleService runs, Guid runId, RunState target, CancellationToken cancellationToken)
    {
        try
        {
            var run = await runs.GetAsync(runId, cancellationToken);
            if (run is null)
            {
                return;
            }

            foreach (var etape in RunStateMachine.PathTo(run.State, target))
            {
                run = await runs.TransitionAsync(runId, etape, cancellationToken);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Un run dont l'état n'a pas avancé reste lisible dans le journal ; une approbation
            // perdue, non.
        }
    }
}
