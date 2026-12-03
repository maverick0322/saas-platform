using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Saas.Platform.Api.Domain;

namespace Saas.Platform.Api.Persistence.Configurations;

internal sealed class TenantConfiguration : IEntityTypeConfiguration<Tenant>
{
    public void Configure(EntityTypeBuilder<Tenant> builder)
    {
        builder.ToTable("tenants", PlatformDbContext.SchemaName, tableBuilder =>
        {
            tableBuilder.HasCheckConstraint(
                "ck_tenants_public_id_length",
                $"char_length(btrim(public_id)) >= {Tenant.PublicIdMinLength}");

            tableBuilder.HasCheckConstraint(
                "ck_tenants_name_length",
                $"char_length(btrim(name)) >= {Tenant.NameMinLength}");

            tableBuilder.HasCheckConstraint(
                "ck_tenants_contact_email_not_empty",
                "char_length(btrim(contact_email)) >= 3");

            tableBuilder.HasCheckConstraint(
                "ck_tenants_operational_state",
                $"operational_state IN ('{TenantOperationalStateExtensions.PendienteAdminCode}', '{TenantOperationalStateExtensions.ActivaCode}', '{TenantOperationalStateExtensions.SuspendidaCode}')");

            tableBuilder.HasCheckConstraint(
                "ck_tenants_max_active_accounts_positive",
                $"max_active_accounts IS NULL OR max_active_accounts >= {Tenant.MinMaxActiveAccounts}");

            tableBuilder.HasCheckConstraint(
                "ck_tenants_commercial_conditions_coherent",
                "(plan_id IS NULL AND valid_from IS NULL AND valid_until IS NULL) OR (plan_id IS NOT NULL AND valid_from IS NOT NULL AND valid_until IS NOT NULL AND valid_until > valid_from)");
        });

        builder.HasKey(tenant => tenant.Id)
            .HasName("pk_tenants");

        builder.Property(tenant => tenant.Id)
            .HasColumnName("id")
            .ValueGeneratedNever();

        builder.Property(tenant => tenant.PublicId)
            .HasColumnName("public_id")
            .HasMaxLength(Tenant.PublicIdMaxLength)
            .IsRequired();

        builder.Property(tenant => tenant.Name)
            .HasColumnName("name")
            .HasMaxLength(Tenant.NameMaxLength)
            .IsRequired();

        builder.Property(tenant => tenant.ContactEmail)
            .HasColumnName("contact_email")
            .HasMaxLength(Tenant.ContactEmailMaxLength)
            .IsRequired();

        builder.Property(tenant => tenant.MaxActiveAccounts)
            .HasColumnName("max_active_accounts");

        builder.Property(tenant => tenant.PlanId)
            .HasColumnName("plan_id");

        builder.Property(tenant => tenant.ValidFrom)
            .HasColumnName("valid_from")
            .HasColumnType("date");

        builder.Property(tenant => tenant.ValidUntil)
            .HasColumnName("valid_until")
            .HasColumnType("date");

        builder.Property(tenant => tenant.OperationalState)
            .HasColumnName("operational_state")
            .HasMaxLength(Tenant.OperationalStateMaxLength)
            .HasConversion(
                state => state.ToCode(),
                code => TenantOperationalStateExtensions.ParseCode(code))
            .HasDefaultValue(TenantOperationalState.PendienteAdmin)
            .ValueGeneratedNever()
            .IsRequired();

        builder.Property(tenant => tenant.UsesBilling)
            .HasColumnName("uses_billing");

        builder.Property(tenant => tenant.CreatedAtUtc)
            .HasColumnName("created_at_utc")
            .IsRequired();

        builder.Property(tenant => tenant.UpdatedAtUtc)
            .HasColumnName("updated_at_utc")
            .IsRequired();

        builder.Property(tenant => tenant.ConcurrencyStamp)
            .HasColumnName("concurrency_stamp")
            .IsConcurrencyToken()
            .IsRequired();

        builder.HasIndex(tenant => tenant.PublicId)
            .IsUnique()
            .HasDatabaseName("ux_tenants_public_id");

        builder.HasIndex(tenant => tenant.PlanId)
            .HasDatabaseName("ix_tenants_plan_id");

        builder.HasOne<Plan>()
            .WithMany()
            .HasForeignKey(tenant => tenant.PlanId)
            .HasConstraintName("fk_tenants_plans_plan_id")
            .OnDelete(DeleteBehavior.Restrict);
    }
}
