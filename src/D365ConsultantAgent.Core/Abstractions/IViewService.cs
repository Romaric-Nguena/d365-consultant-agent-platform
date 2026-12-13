namespace D365ConsultantAgent.Core.Abstractions;

/// <summary>
/// Input for create_view. When FetchXml is omitted, the server builds it from the columns;
/// when provided, it is validated server-side (structure + existing columns) before any write.
/// The LayoutXml is always built server-side (invariant I3).
/// </summary>
public sealed record CreateViewInput(
    string TableLogicalName,
    string Name,
    IReadOnlyList<string> Columns,
    string? FetchXml = null,
    string? Description = null);

/// <summary>Input for update_view_fetchxml. Columns default to the fetch attributes, in order.</summary>
public sealed record UpdateViewFetchXmlInput(
    Guid ViewId,
    string FetchXml,
    IReadOnlyList<string>? Columns = null);

/// <summary>Outcome of a view operation.</summary>
public sealed record ViewOperationResult(
    string Operation,
    string SolutionUniqueName,
    Guid ViewId,
    string Name,
    string TableLogicalName);

/// <summary>Raised when a FetchXML/columns payload fails server-side validation. Messages are actionable.</summary>
public sealed class FetchXmlValidationException : InvalidOperationException
{
    public FetchXmlValidationException(string message)
        : base($"FetchXML refused: {message}")
    {
    }
}

/// <summary>
/// View (savedquery) write operations of the run's FIX: FetchXML validated in code against the
/// table metadata, LayoutXML generated server-side, view added to the FIX and the table
/// published (scoped) so the change is visible in the app.
/// </summary>
public interface IViewService
{
    Task<ViewOperationResult> CreateViewAsync(Guid runId, CreateViewInput input, CancellationToken cancellationToken = default);

    Task<ViewOperationResult> UpdateViewFetchXmlAsync(Guid runId, UpdateViewFetchXmlInput input, CancellationToken cancellationToken = default);
}
