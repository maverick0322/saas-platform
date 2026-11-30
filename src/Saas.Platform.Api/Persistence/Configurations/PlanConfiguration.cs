using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Saas.Platform.Api.Domain;

namespace Saas.Platform.Api.Persistence.Configurations;

internal sealed class PlanConfiguration : IEntityTypeConfiguration<Plan>
{
    public void Configure(EntityTypeBuilder<Plan> builder)
    {
        builder.ToTable("plans", PlatformDbContext.SchemaName, tableBuilder =>
        {
            tableBuilder.HasCheckConstraint(
                "ck_plans_code_length",
                $"char_length(btrim(code)) >= {Plan.CodeMinLength}");

            tableBuilder.HasCheckConstraint(
                "ck_plans_name_length",
                $"char_length(btrim(name)) >= {Plan.NameMinLength}");

            tableBuilder.HasCheckConstraint(
                "ck_plans_max_active_accounts_positive",
                $"max_active_accounts >= {Plan.MinMaxActiveAccounts}");
        });

        builder.HasKey(plan => plan.Id)
            .HasName("pk_plans");

        builder.Property(plan => plan.Id)
            .HasColumnName("id")
            .ValueGeneratedNever();

        builder.Property(plan => plan.Code)
            .HasColumnName("code")
            .HasMaxLength(Plan.CodeMaxLength)
            .IsRequired();

        builder.Property(plan => plan.Name)
            .HasColumnName("name")
            .HasMaxLength(Plan.NameMaxLength)
            .IsRequired();

        builder.Property(plan => plan.MaxActiveAccounts)
            .HasColumnName("max_active_accounts")
            .IsRequired();

        builder.Property(plan => plan.CreatedAtUtc)
            .HasColumnName("created_at_utc")
            .IsRequired();

        builder.HasIndex(plan => plan.Code)
            .IsUnique()
            .HasDatabaseName("ux_plans_code");
    }
}
