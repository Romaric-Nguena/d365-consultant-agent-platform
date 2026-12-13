namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Run lifecycle state machine (cadrage §5): Analysis → AwaitingG1 → Implementation → Quality
/// → AwaitingG2 → Closed, with escalation from any active state, rework loops from the gates
/// and from Quality. Transition rules are code, not prompts — illegal moves throw.
/// </summary>
public static class RunStateMachine
{
    private static readonly IReadOnlyDictionary<RunState, RunState[]> Allowed = new Dictionary<RunState, RunState[]>
    {
        [RunState.Analysis] = [RunState.AwaitingG1, RunState.Escalated],
        [RunState.AwaitingG1] = [RunState.Implementation, RunState.Analysis, RunState.Escalated],
        [RunState.Implementation] = [RunState.Quality, RunState.Escalated],
        [RunState.Quality] = [RunState.AwaitingG2, RunState.Implementation, RunState.Escalated],
        [RunState.AwaitingG2] = [RunState.Closed, RunState.Implementation, RunState.Escalated],
        [RunState.Closed] = [],
        [RunState.Escalated] = [],
    };

    /// <summary>
    /// L'ordre d'avancement du cycle de vie. Il sert a repondre « suis-je deja passe par la ? »,
    /// question que <see cref="CanTransition"/> ne pose pas : elle ne connait que le pas suivant.
    /// </summary>
    private static readonly RunState[] Progression =
    [
        RunState.Analysis, RunState.AwaitingG1, RunState.Implementation,
        RunState.Quality, RunState.AwaitingG2, RunState.Closed,
    ];

    /// <summary>
    /// Le chemin a parcourir pour amener un run de <paramref name="from"/> a <paramref name="to"/>,
    /// pas a pas (#47).
    ///
    /// <para><b>Pourquoi un chemin et pas une transition.</b> Les evenements qui portent
    /// reellement l'avancement sont espaces : entre le demarrage et l'approbation G1, le run passe
    /// par AwaitingG1 sans qu'aucun tool ne le represente. Exiger de l'appelant qu'il enchaine les
    /// sauts lui-meme, c'est garantir que personne ne le fera — et c'est exactement ce qui s'est
    /// passe : <c>TransitionAsync</c> n'etait appele que par la cloture et l'escalade, donc un run
    /// livre de bout en bout affichait encore « Analysis ».</para>
    ///
    /// <para>Rend une liste <b>vide</b> quand il n'y a rien a faire : deja arrive, deja plus loin,
    /// ou etat terminal (escalade). Reculer n'est jamais propose — un run escalade le reste, et une
    /// boucle de rework se demande explicitement.</para>
    /// </summary>
    public static IReadOnlyList<RunState> PathTo(RunState from, RunState to)
    {
        var depart = Array.IndexOf(Progression, from);
        var arrivee = Array.IndexOf(Progression, to);

        // Etat hors progression (Escalated), cible inconnue, ou deja au niveau demande.
        if (depart < 0 || arrivee < 0 || arrivee <= depart)
        {
            return [];
        }

        return Progression[(depart + 1)..(arrivee + 1)];
    }

    public static bool CanTransition(RunState from, RunState to) =>
        Allowed.TryGetValue(from, out var targets) && targets.Contains(to);

    public static bool IsTerminal(RunState state) =>
        Allowed.TryGetValue(state, out var targets) && targets.Length == 0;

    /// <summary>Throws <see cref="InvalidRunStateTransitionException"/> when the move is illegal.</summary>
    public static void EnsureTransition(RunState from, RunState to)
    {
        if (!CanTransition(from, to))
        {
            throw new InvalidRunStateTransitionException(from, to);
        }
    }
}

/// <summary>Raised when a run state transition violates the state machine.</summary>
public sealed class InvalidRunStateTransitionException : InvalidOperationException
{
    public InvalidRunStateTransitionException(RunState from, RunState to)
        : base($"Illegal run state transition: {from} → {to}.")
    {
        From = from;
        To = to;
    }

    public RunState From { get; }

    public RunState To { get; }
}
