using System.Text.RegularExpressions;
using D365ConsultantAgent.Core.Abstractions;

namespace D365ConsultantAgent.ControlPlane.Artifacts;

/// <summary>
/// Builds and validates artifact references (<c>&lt;tenant&gt;/&lt;workItem&gt;/&lt;runId&gt;/&lt;name&gt;</c>).
/// Segments are whitelisted to keep references safe as file paths and blob names
/// (no traversal, no separators smuggling).
/// </summary>
public static partial class ArtifactReference
{
    [GeneratedRegex("^[A-Za-z0-9][A-Za-z0-9._-]{0,127}$")]
    private static partial Regex SafeSegment();

    public static string Build(string tenantSchema, ArtifactLocation location)
    {
        TenantSchemaName.Validate(tenantSchema);
        ValidateSegment(location.WorkItemId, nameof(location.WorkItemId));

        if (string.IsNullOrWhiteSpace(location.Name))
        {
            throw new ArgumentException("Artifact name is required.", nameof(location));
        }

        foreach (var segment in location.Name.Split('/'))
        {
            ValidateSegment(segment, nameof(location.Name));
        }

        return $"{tenantSchema}/{location.WorkItemId}/{location.RunId:D}/{location.Name}";
    }

    /// <summary>Refuses any reference that does not belong to the given tenant.</summary>
    public static void EnsureOwnedByTenant(string reference, string tenantSchema)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(reference);
        TenantSchemaName.Validate(tenantSchema);

        if (!reference.StartsWith($"{tenantSchema}/", StringComparison.Ordinal))
        {
            throw new UnauthorizedAccessException(
                $"Artifact reference '{reference}' does not belong to tenant '{tenantSchema}'.");
        }

        foreach (var segment in reference.Split('/').Skip(1))
        {
            if (segment is "." or ".." || segment.Length == 0)
            {
                throw new ArgumentException($"Artifact reference '{reference}' contains an invalid segment.", nameof(reference));
            }
        }
    }

    private static void ValidateSegment(string segment, string paramName)
    {
        if (segment is null || !SafeSegment().IsMatch(segment))
        {
            throw new ArgumentException(
                $"'{segment}' is not a valid artifact path segment (expected: ^[A-Za-z0-9][A-Za-z0-9._-]{{0,127}}$).",
                paramName);
        }
    }
}
