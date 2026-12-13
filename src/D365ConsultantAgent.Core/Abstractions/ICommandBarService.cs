namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>
/// Command bar customization (F-503) on MODERN commanding — the <c>appaction</c> table,
/// verified against Learn (« appaction EntityType », « Command bar customization
/// limitations », 19/07/2026). A button carries JavaScript when code is needed, or nothing
/// but configuration otherwise (plain button, classic visibility rules, hiding).
/// Coded limitation: a pre-existing CLASSIC command cannot be customized this way until the
/// platform migrates it to the modern infrastructure — the service refuses explicitly rather
/// than failing obscurely.
/// </summary>
public interface ICommandBarService
{
    Task<CommandButtonResult> AddButtonAsync(Guid runId, AddCommandButtonInput input, CancellationToken cancellationToken = default);

    Task<CommandButtonResult> UpdateButtonAsync(Guid runId, UpdateCommandButtonInput input, CancellationToken cancellationToken = default);

    Task<CommandButtonResult> HideButtonAsync(Guid runId, string uniqueName, bool hidden = true, CancellationToken cancellationToken = default);

    /// <summary>Lists the modern commands of a table (what can actually be customized).</summary>
    Task<IReadOnlyList<CommandButtonInfo>> ListButtonsAsync(string tableLogicalName, string? location = null, CancellationToken cancellationToken = default);
}

/// <summary>
/// New button. Leave <paramref name="JavaScriptWebResource"/> null for a configuration-only
/// button (no code): useful for a group, or a button whose visibility is driven by classic
/// rules.
/// </summary>
public sealed record AddCommandButtonInput(
    string TableLogicalName,
    string Label,
    string Location = "Form",
    string? UniqueName = null,
    string? JavaScriptWebResource = null,
    string? JavaScriptFunction = null,
    string? JavaScriptParameters = null,
    string? Tooltip = null,
    string? FontIcon = null,
    decimal? Sequence = null,
    /// <summary>
    /// L'application dont la barre de commandes reçoit le bouton (#158). Omis, le service la déduit
    /// quand une seule application expose la table, et <b>refuse</b> quand il y en a zéro ou
    /// plusieurs : le choix devient alors une décision de gate, pas une devinette.
    /// </summary>
    string? AppUniqueName = null);

/// <summary>Changes to an existing modern command (null = untouched).</summary>
public sealed record UpdateCommandButtonInput(
    string UniqueName,
    string? Label = null,
    string? Tooltip = null,
    string? FontIcon = null,
    decimal? Sequence = null,
    string? JavaScriptWebResource = null,
    string? JavaScriptFunction = null,
    string? JavaScriptParameters = null);

/// <param name="Replaces">
/// Le nom unique de l'ancienne commande que celle-ci remplace (#176), quand l'appel a servi à
/// migrer un bouton écrit avant #158. L'ancienne reste **masquée dans l'environnement** — aucun
/// tool ne supprime une commande — et reste un composant de sa solution FIX. Le dire ici évite que
/// la migration passe pour une création ordinaire dans le rapport de livraison.
/// </param>
public sealed record CommandButtonResult(
    string Operation,
    string SolutionUniqueName,
    Guid CommandId,
    string UniqueName,
    string Label,
    string Location,
    bool Hidden,
    string ActionType,
    string? Replaces = null);

/// <summary>A modern command as it exists in the environment.</summary>
/// <param name="DesignerEditable">
/// Ce bouton est-il listé par le concepteur de commandes, donc reprenable à la main par le client
/// (#158) ? Faux pour les noms à trois segments écrits avant le 26/08/2026 : ils fonctionnent, ils
/// s'exportent, et aucune interface Microsoft ne sait les modifier.
/// </param>
/// <param name="FontIcon">
/// L'icône Fluent du bouton. <b>Null signifie qu'aucune n'a été posée</b>, et la plateforme affiche
/// alors une pièce de puzzle générique — un bouton qui a l'air inachevé, à côté d'Enregistrer et de
/// Supprimer. Constaté le 25/08/2026 sur le bouton <i>Submit</i> du ticket 205 : le paramètre
/// existait, personne ne l'avait rempli, et <b>rien ne permettait de s'en apercevoir sans ouvrir
/// l'application</b>. Le rendre ici, c'est pouvoir auditer l'existant.
/// </param>
public sealed record CommandButtonInfo(
    Guid Id,
    string UniqueName,
    string? Label,
    string Location,
    bool Hidden,
    bool IsManaged,
    string? JavaScriptWebResource = null,
    string? JavaScriptFunction = null,
    string? JavaScriptParameters = null,
    string? FontIcon = null,
    bool DesignerEditable = false);

/// <summary>Raised when a command bar operation is refused (coded rule, nothing written).</summary>
public sealed class CommandBarException : InvalidOperationException
{
    public CommandBarException(string message) : base(message)
    {
    }
}
