using System.Security.Cryptography;
using System.Text;

namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Canonical plan hashing (invariant I2): SHA-256 over the exact UTF-8 bytes of the plan JSON,
/// lowercase hex. Any modification of the plan — even whitespace — yields a different hash and
/// invalidates prior approvals by construction.
/// </summary>
public static class PlanHash
{
    public static string Compute(string planJson)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(planJson);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(planJson))).ToLowerInvariant();
    }
}
