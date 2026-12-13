namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>Input for upsert_webresource (JavaScript, MVP write scope).</summary>
public sealed record UpsertWebResourceInput(
    string Name,
    string JavaScript,
    string? DisplayName = null,
    string? Description = null);

/// <summary>Outcome of a web resource operation.</summary>
/// <param name="SourceWarning">
/// Averti quand le code deploye **n'est pas versionne** dans le depot du client (#92).
///
/// <para>Un `upsert_webresource` appele sans copie de travail — depuis Claude ou Copilot Studio,
/// ou depuis l'heberge — met le JavaScript dans Dataverse et **nulle part ailleurs** : ni revue,
/// ni historique, ni diff au prochain ticket. Et le run se termine au vert. C'est la forme de
/// defaut qui revient depuis #51 : un succes annonce sur quelque chose d'incomplet. Le dire ne
/// corrige pas le manque, mais il cesse d'etre invisible.</para>
/// </param>
public sealed record WebResourceOperationResult(
    string Operation,
    string SolutionUniqueName,
    Guid WebResourceId,
    string Name,
    bool Created,
    string? SourceWarning = null);

/// <summary>
/// Raised when a name violates the client naming conventions (cadrage §8.2 — blocking warning,
/// enforced server-side). The expected pattern is part of the message.
/// </summary>
public sealed class NamingConventionViolationException : InvalidOperationException
{
    public NamingConventionViolationException(string name, string expectation)
        : base($"Name '{name}' refused: {expectation}")
    {
        Name = name;
    }

    public string Name { get; }
}

/// <summary>
/// JavaScript web resource operations of the run's FIX: naming convention of the client profile
/// applied server-side (blocking), upsert (create or update by name), explicit publish.
/// </summary>
public interface IWebResourceService
{
    Task<WebResourceOperationResult> UpsertAsync(Guid runId, UpsertWebResourceInput input, CancellationToken cancellationToken = default);

    Task<WebResourceOperationResult> PublishAsync(Guid runId, string name, CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the published content of a web resource. No run, no plan: reading changes nothing,
    /// and gating it would have made the very diagnosis it serves impossible.
    /// </summary>
    Task<WebResourceContent?> ReadAsync(string name, CancellationToken cancellationToken = default);
}

/// <summary>
/// The published content of a web resource. <see cref="Managed"/> matters as much as the script
/// itself: a managed resource can be read but never modified, so knowing it up front spares a
/// refusal at write time.
/// </summary>
public sealed record WebResourceContent(
    string Name,
    Guid WebResourceId,
    bool Managed,
    string? JavaScript,
    int Length);
