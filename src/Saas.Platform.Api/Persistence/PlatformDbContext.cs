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
    }
}
