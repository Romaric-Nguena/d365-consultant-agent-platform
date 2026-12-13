namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// ESN-level engineering defaults (proposition #12, 3-level model: Product coded rules →
/// ESN operator defaults → per-client overrides). One D365ConsultantAgent instance serves one ESN
/// (MVP), so this layer is host configuration — section <c>Esn</c> — surfaced read-only by
/// the AdminApi and inherited by every tenant unless its ClientProfile overrides it.
/// </summary>
public sealed class EsnProfileOptions
{
    public const string SectionName = "Esn";

    /// <summary>ESN display name (e.g. the operator running this instance).</summary>
    public string? Name { get; set; }

    /// <summary>
    /// Default naming conventions JSON (same shape as ClientProfile.NamingConventionsJson:
    /// columnPatterns + webResourceNameRegex). Client profiles override per key.
    /// </summary>
    public string? NamingConventionsJson { get; set; }
}
