namespace D365ConsultantAgent.Core;

/// <summary>
/// Marker type used for assembly scanning (DI registration, test discovery).
/// The real domain model (runs, locks, approvals, plans) arrives with F-002+.
/// </summary>
public sealed class AssemblyMarker
{
    private AssemblyMarker()
    {
    }
}
