using D365ConsultantAgent.Core.Domain;

namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>
/// Form (systemform) read and semantic patch (F-501). The FormXML is never produced by the
/// LLM (invariant I3): the agent calls named operations, the server validates them against
/// the table metadata and the current form, then applies targeted edits.
/// </summary>
public interface IFormService
{
    /// <summary>Returns a form with its FormXML and an inventory of what it already carries.</summary>
    Task<FormDescriptor> GetFormAsync(string tableLogicalName, string? formName = null, CancellationToken cancellationToken = default);

    /// <summary>Applies the operations in order (all-or-nothing), adds the form to the run's FIX and publishes the table.</summary>
    Task<FormPatchResult> PatchFormAsync(Guid runId, PatchFormInput input, CancellationToken cancellationToken = default);
}

/// <summary>A form and what it currently holds (tabs, sections, bound columns, libraries).</summary>
/// <param name="SelectedByDefault">Voir <see cref="DataverseFormInfo.SelectedByDefault"/> (#146).</param>
/// <param name="OtherMainForms">Les autres formulaires principaux de la table.</param>
/// <param name="Warning">
/// Renseigné uniquement quand le résultat peut tromper — c'est-à-dire quand le formulaire a été
/// choisi par défaut alors que la table en porte d'autres. Aucun avertissement quand il n'y a rien à
/// dire : un avertissement permanent n'est plus lu (#118).
/// </param>
public sealed record FormDescriptor(
    Guid Id,
    string Name,
    string TableLogicalName,
    bool IsManaged,
    string FormXml,
    IReadOnlyList<string> Tabs,
    IReadOnlyList<string> Sections,
    IReadOnlyList<string> BoundColumns,
    IReadOnlyList<string> Libraries,
    bool SelectedByDefault = false,
    IReadOnlyList<string>? OtherMainForms = null,
    string? Warning = null);

/// <summary>Input of patch_form: the target form and the ordered operations.</summary>
public sealed record PatchFormInput(
    string TableLogicalName,
    string? FormName,
    IReadOnlyList<FormPatchOperation> Operations);

/// <summary>Result of a form patch.</summary>
public sealed record FormPatchResult(
    string Operation,
    string SolutionUniqueName,
    Guid FormId,
    string FormName,
    IReadOnlyList<string> AppliedOperations);
