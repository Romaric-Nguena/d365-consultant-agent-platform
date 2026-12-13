namespace D365ConsultantAgent.Core.Domain;

/// <summary>
/// Raised when a schema name does not carry the customization prefix of the publisher
/// retained for the run's FIX (cadrage §8.2 — conventions enforced server-side).
/// </summary>
public sealed class PrefixViolationException : InvalidOperationException
{
    public PrefixViolationException(string schemaName, string expectedPrefix)
        : base($"Schema name '{schemaName}' refused: it must start with the publisher prefix '{expectedPrefix}_' of the run's FIX solution.")
    {
        SchemaName = schemaName;
        ExpectedPrefix = expectedPrefix;
    }

    public string SchemaName { get; }

    public string ExpectedPrefix { get; }
}
