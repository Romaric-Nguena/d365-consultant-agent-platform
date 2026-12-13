namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>Outcome of a solution component operation.</summary>
public sealed record ComponentOperationResult(
    string SolutionUniqueName,
    string ComponentType,
    Guid ComponentId,
    string Operation);

/// <summary>
/// One dependency required by the FIX content but absent from it. <paramref name="ProvidedBySolution"/>
/// names the managed solution that already supplies it in the target, and is null for a real gap.
/// </summary>
public sealed record MissingDependencyInfo(
    string RequiredComponentType,
    Guid RequiredComponentId,
    string DependentComponentType,
    Guid DependentComponentId,
    string? ProvidedBySolution = null,
    /// <summary>
    /// Nom logique du composant REQUIS (#52) — celui qu'on ecrit dans une requete ou du code. Le
    /// rapport ne rendait que des GUID, la ou le Solution Checker rend des noms : le consultant
    /// recevait un refus et cinq identifiants opaques, sans chemin d'action.
    /// </summary>
    string? RequiredName = null,
    /// <summary>Nom d'affichage du composant requis : celui que le metier reconnait.</summary>
    string? RequiredDisplayName = null,
    /// <summary>Nom logique du composant DEPENDANT — celui qui reclame le precedent.</summary>
    string? DependentName = null);

/// <summary>
/// Missing-dependency report of a FIX solution, produced before any export attempt.
///
/// <para>Dataverse reports every unsatisfied reference, and most of them are its own plumbing: a Money
/// column alone drags in the currency table, its base/rate columns and their relationship. Shipping
/// those inside a client FIX would be wrong — they belong to Microsoft and already exist in the target.
/// So the report separates <paramref name="Missing"/> (the client's own components: genuine blockers
/// that must be added to the FIX) from <paramref name="ProvidedByTarget"/> (components owned by a
/// managed solution: informational, provided the target has that solution installed).</para>
///
/// <para><paramref name="ExportReady"/> only counts the blockers. A dependency we could not attribute
/// to any solution is counted as a blocker — the gate fails safe.</para>
/// </summary>
/// <param name="SelfReferencing">
/// Rows where the platform reports a component as required by <b>itself</b>. No action can satisfy
/// them — adding the component leaves the row in place — and they do <b>not</b> block an export:
/// proven on 29/07/2026, a FIX reporting one exported successfully. They are surfaced rather than
/// dropped, because hiding platform output would be its own trap, but they are excluded from
/// <paramref name="ExportReady"/>: a gate that cannot be opened by any action is not a gate, it is
/// a wall, and an agent following the documented remedy loops until it gives up on a delivery that
/// was ready.
/// </param>
/// <param name="Missing">
/// Les vrais defauts d'empaquetage : des composants que **ce run a crees ou modifies** et qui ne
/// sont pas dans la FIX. Eux seuls bloquent l'export.
/// </param>
/// <param name="Preexisting">
/// Des composants du client que la FIX **reference sans les avoir touches** — les autres colonnes
/// d'un formulaire modifie, par exemple. Signales, jamais bloquants (ADR-017, #53).
/// </param>
public sealed record MissingDependencyReport(
    string SolutionUniqueName,
    bool ExportReady,
    IReadOnlyList<MissingDependencyInfo> Missing,
    IReadOnlyList<MissingDependencyInfo> ProvidedByTarget,
    IReadOnlyList<MissingDependencyInfo> SelfReferencing,
    IReadOnlyList<MissingDependencyInfo>? Preexisting = null);

/// <summary>
/// Segmented content management of the run's FIX solution (invariant I4, coded rule):
/// only components/subcomponents are added — never a whole table — and required
/// dependencies are reported for controlled, explicit addition.
/// </summary>
public interface IFixComponentService
{
    /// <param name="includeSubcomponents">
    /// Laisse le serveur trancher quand il vaut <c>null</c> : une table que le journal du run montre
    /// comme créée ici rejoint la FIX complète, toute autre reste segmentée (I4).
    ///
    /// <para><b>À renseigner uniquement quand le journal ne PEUT pas trancher</b> (#138) — le cas
    /// mesuré : le <c>create_table</c> a expiré côté client, donc il a journalisé un échec sans
    /// identifiant de métadonnée, et rien ne rattache plus la table à ce run. Sans cette sortie, la
    /// solution reste amputée de ses formulaires et de ses vues, et aucun outil ne permet de la
    /// réparer.</para>
    /// </param>
    Task<ComponentOperationResult> AddComponentAsync(
        Guid runId, string componentType, Guid componentId,
        bool? includeSubcomponents = null, CancellationToken cancellationToken = default);

    Task<ComponentOperationResult> RemoveComponentAsync(
        Guid runId, string componentType, Guid componentId, CancellationToken cancellationToken = default);

    Task<MissingDependencyReport> CheckMissingDependenciesAsync(
        Guid runId, CancellationToken cancellationToken = default);
}
