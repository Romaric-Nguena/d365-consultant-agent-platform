namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Raised when a requested publisher violates the client rules (invariant I8):
/// outside the whitelist, the Dataverse default publisher, or unknown in the environment.
/// </summary>
public sealed class PublisherNotAllowedException : InvalidOperationException
{
    public PublisherNotAllowedException(string publisher, string reason)
        : base($"Publisher '{publisher}' refused: {reason}")
    {
        Publisher = publisher;
        Reason = reason;
    }

    public string Publisher { get; }

    public string Reason { get; }
}

/// <summary>Raised when the tenant has no usable client profile for the requested operation.</summary>
public sealed class ClientProfileMissingException : InvalidOperationException
{
    public ClientProfileMissingException(string detail)
        : base($"Client profile problem: {detail}")
    {
    }
}
