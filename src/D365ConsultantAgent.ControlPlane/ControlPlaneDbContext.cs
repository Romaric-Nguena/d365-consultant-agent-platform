using D365ConsultantAgent.Core.Domain;
using Microsoft.EntityFrameworkCore;

namespace D365ConsultantAgent.ControlPlane;

/// <summary>
/// Control database context. Multi-tenancy is schema-based: the model is schema-agnostic and
/// every connection carries `Search Path=&lt;tenant schema&gt;` (see
/// <see cref="ControlPlaneDbContextOptionsFactory"/>), so identical tables live in one schema
/// per client. The action log is enforced append-only at save time (invariant I5).
/// </summary>
public class ControlPlaneDbContext : DbContext
{
    public ControlPlaneDbContext(DbContextOptions<ControlPlaneDbContext> options)
        : base(options)
    {
    }

    public DbSet<Run> Runs => Set<Run>();

    public DbSet<ActionLogEntry> ActionLog => Set<ActionLogEntry>();

    public DbSet<ComponentLock> ComponentLocks => Set<ComponentLock>();

    public DbSet<Approval> Approvals => Set<Approval>();

    public DbSet<ClientProfile> ClientProfiles => Set<ClientProfile>();

    public DbSet<UsageRecord> UsageRecords => Set<UsageRecord>();

    public DbSet<KnowledgeSnapshot> KnowledgeSnapshots => Set<KnowledgeSnapshot>();

    public DbSet<KnowledgeComponent> KnowledgeComponents => Set<KnowledgeComponent>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        ThrowIfActionLogMutated();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        ThrowIfActionLogMutated();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    private void ThrowIfActionLogMutated()
    {
        var mutated = ChangeTracker.Entries<ActionLogEntry>()
            .Any(entry => entry.State is EntityState.Modified or EntityState.Deleted);

        if (mutated)
        {
            throw new InvalidOperationException(
                "ff_actionlog is append-only: update and delete are not allowed (invariant I5).");
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Run>(entity =>
        {
            entity.ToTable("ff_run");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.WorkItemId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Type).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.State).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.Summary).HasMaxLength(2000);
            entity.Property(x => x.FixSolutionUniqueName).HasMaxLength(128);
            entity.HasIndex(x => x.WorkItemId);
            entity.HasIndex(x => x.State);
        });

        modelBuilder.Entity<ActionLogEntry>(entity =>
        {
            entity.ToTable("ff_actionlog");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedOnAdd();
            entity.Property(x => x.WorkItemId).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ToolName).HasMaxLength(128).IsRequired();
            entity.Property(x => x.Outcome).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.Actor).HasMaxLength(256);
            entity.Property(x => x.PayloadJson).HasColumnType("jsonb");
            entity.Property(x => x.ArtifactRef).HasMaxLength(1024);
            entity.HasIndex(x => x.RunId);
            entity.HasIndex(x => x.OccurredAtUtc);
        });

        modelBuilder.Entity<ComponentLock>(entity =>
        {
            entity.ToTable("ff_componentlock");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.ComponentId).HasMaxLength(256).IsRequired();
            entity.Property(x => x.ComponentType).HasMaxLength(64).IsRequired();
            entity.Property(x => x.WorkItemId).HasMaxLength(64).IsRequired();
            entity.HasIndex(x => new { x.ComponentType, x.ComponentId }).IsUnique();
            entity.HasIndex(x => x.ExpiresAtUtc);
        });

        modelBuilder.Entity<Approval>(entity =>
        {
            entity.ToTable("ff_approval");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Gate).HasConversion<string>().HasMaxLength(8);
            entity.Property(x => x.PlanHash).HasMaxLength(64).IsRequired();
            entity.Property(x => x.PlanArtifactRef).HasMaxLength(1024);
            entity.Property(x => x.ApprovedBy).HasMaxLength(256).IsRequired();
            entity.HasIndex(x => new { x.RunId, x.Gate });
        });

        modelBuilder.Entity<ClientProfile>(entity =>
        {
            entity.ToTable("ff_clientprofile");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Name).HasMaxLength(256).IsRequired();
            entity.Property(x => x.DefaultPublisher).HasMaxLength(128);
            entity.Property(x => x.AllowedPublishersJson).HasColumnType("jsonb");
            entity.Property(x => x.NamingConventionsJson).HasColumnType("jsonb");
            entity.Property(x => x.WriteScopeJson).HasColumnType("jsonb");
            entity.Property(x => x.ConnectionsJson).HasColumnType("jsonb");
            entity.HasIndex(x => x.Name).IsUnique();
        });

        modelBuilder.Entity<KnowledgeSnapshot>(entity =>
        {
            entity.ToTable("ff_kn_snapshot");
            entity.HasKey(x => x.Id);
            entity.HasIndex(x => x.TakenAtUtc);
        });

        modelBuilder.Entity<KnowledgeComponent>(entity =>
        {
            entity.ToTable("ff_kn_component");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedOnAdd();
            entity.Property(x => x.ComponentType).HasMaxLength(32).IsRequired();
            entity.Property(x => x.Name).HasMaxLength(256).IsRequired();
            entity.Property(x => x.DisplayName).HasMaxLength(512);
            entity.Property(x => x.ParentTable).HasMaxLength(128);
            entity.Property(x => x.DataJson).HasColumnType("jsonb").IsRequired();
            entity.HasIndex(x => new { x.ComponentType, x.Name });
            entity.HasIndex(x => x.ParentTable);
            entity.HasIndex(x => x.SnapshotId);
        });

        modelBuilder.Entity<UsageRecord>(entity =>
        {
            entity.ToTable("ff_usage");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedOnAdd();
            entity.Property(x => x.Kind).HasConversion<string>().HasMaxLength(32);
            entity.Property(x => x.WorkItemId).HasMaxLength(64);
            entity.Property(x => x.Unit).HasMaxLength(32).IsRequired();
            entity.Property(x => x.MetadataJson).HasColumnType("jsonb");
            entity.Property(x => x.UserId).HasMaxLength(64);
            entity.Property(x => x.UserName).HasMaxLength(256);
            entity.HasIndex(x => x.OccurredAtUtc);
            entity.HasIndex(x => x.Kind);
            entity.HasIndex(x => x.UserId);
        });
    }
}
