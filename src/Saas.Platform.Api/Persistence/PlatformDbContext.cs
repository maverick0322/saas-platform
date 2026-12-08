using Microsoft.EntityFrameworkCore;
using Saas.Platform.Api.Domain;
using Saas.Platform.Api.Persistence.Configurations;

namespace Saas.Platform.Api.Persistence;

public sealed class PlatformDbContext(DbContextOptions<PlatformDbContext> options) : DbContext(options)
{
    public const string SchemaName = "platform";
    public const string MigrationsHistoryTableName = "__ef_migrations_history";

    public DbSet<Tenant> Tenants => Set<Tenant>();

    public DbSet<Plan> Plans => Set<Plan>();

    public DbSet<TenantProvisioningOperation> TenantProvisioningOperations => Set<TenantProvisioningOperation>();

    public DbSet<GovernanceAuditEvent> GovernanceAuditEvents => Set<GovernanceAuditEvent>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema(SchemaName);
        modelBuilder.ApplyConfiguration(new TenantConfiguration());
        modelBuilder.ApplyConfiguration(new PlanConfiguration());
        modelBuilder.ApplyConfiguration(new TenantProvisioningOperationConfiguration());
        modelBuilder.Entity<ServiceDatabasePreparationEvidence>(builder =>
        {
            builder.ToTable("service_database_preparation_evidence", SchemaName);
            builder.HasKey(evidence => new { evidence.OperationId, evidence.Revision });
            builder.Property(evidence => evidence.OperationId).HasColumnName("operation_id");
            builder.Property(evidence => evidence.Revision).HasColumnName("revision").HasMaxLength(32);
            builder.Property(evidence => evidence.ConfirmedAtUtc).HasColumnName("confirmed_at_utc");
            builder.HasOne<TenantProvisioningOperation>().WithMany().HasForeignKey(evidence => evidence.OperationId)
                .OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<GovernanceAuditEvent>(builder =>
        {
            builder.ToTable("governance_audit_events", SchemaName);
            builder.HasKey(e => e.Id);
            builder.Property(e => e.Id).HasColumnName("id");
            builder.Property(e => e.TenantId).HasColumnName("tenant_id");
            builder.Property(e => e.TenantPublicId).HasColumnName("tenant_public_id").HasMaxLength(GovernanceAuditEvent.TenantPublicIdMaxLength);
            builder.Property(e => e.TenantName).HasColumnName("tenant_name").HasMaxLength(GovernanceAuditEvent.TenantNameMaxLength);
            builder.Property(e => e.EventType).HasColumnName("event_type").HasMaxLength(GovernanceAuditEvent.EventTypeMaxLength).IsRequired();
            builder.Property(e => e.ActorSubjectId).HasColumnName("actor_subject_id");
            builder.Property(e => e.Summary).HasColumnName("summary").HasMaxLength(GovernanceAuditEvent.SummaryMaxLength).IsRequired();
            builder.Property(e => e.OccurredAtUtc).HasColumnName("occurred_at_utc");
            builder.HasIndex(e => e.OccurredAtUtc).HasDatabaseName("ix_governance_audit_events_occurred_at_utc");
            builder.HasIndex(e => new { e.TenantId, e.OccurredAtUtc }).HasDatabaseName("ix_governance_audit_events_tenant_occurred_at");
        });
    }
}
