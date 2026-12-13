namespace D365ConsultantAgent.Core.Domain;

/// <summary>Header of a knowledge snapshot (ff_kn_snapshot).</summary>
public class KnowledgeSnapshot
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public DateTime TakenAtUtc { get; set; } = DateTime.UtcNow;

    public int ComponentCount { get; set; }
}

/// <summary>One normalized component of the knowledge base (ff_kn_component, JSONB payload).</summary>
public class KnowledgeComponent
{
    public long Id { get; set; }

    public Guid SnapshotId { get; set; }

    /// <summary>table | solution | form | view | pluginstep | flow.</summary>
    public required string ComponentType { get; set; }

    public required string Name { get; set; }

    public string? DisplayName { get; set; }

    /// <summary>Owning table logical name for forms/views, when applicable.</summary>
    public string? ParentTable { get; set; }

    /// <summary>Normalized JSON payload of the component.</summary>
    public required string DataJson { get; set; }
}
