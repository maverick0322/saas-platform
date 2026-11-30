using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Saas.Platform.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddPlansAndTenantCommercialConditions : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "plans",
                schema: "platform",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    name = table.Column<string>(type: "character varying(150)", maxLength: 150, nullable: false),
                    max_active_accounts = table.Column<int>(type: "integer", nullable: false),
                    created_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("pk_plans", x => x.id);
                    table.CheckConstraint("ck_plans_code_length", "char_length(btrim(code)) >= 2");
                    table.CheckConstraint("ck_plans_max_active_accounts_positive", "max_active_accounts >= 1");
                    table.CheckConstraint("ck_plans_name_length", "char_length(btrim(name)) >= 2");
                });

            migrationBuilder.CreateIndex(
                name: "ux_plans_code",
                schema: "platform",
                table: "plans",
                column: "code",
                unique: true);

            migrationBuilder.AddColumn<Guid>(
                name: "plan_id",
                schema: "platform",
                table: "tenants",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "valid_from",
                schema: "platform",
                table: "tenants",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "valid_until",
                schema: "platform",
                table: "tenants",
                type: "date",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "ix_tenants_plan_id",
                schema: "platform",
                table: "tenants",
                column: "plan_id");

            migrationBuilder.AddCheckConstraint(
                name: "ck_tenants_commercial_conditions_coherent",
                schema: "platform",
                table: "tenants",
                sql: "(plan_id IS NULL AND valid_from IS NULL AND valid_until IS NULL) OR (plan_id IS NOT NULL AND valid_from IS NOT NULL AND valid_until IS NOT NULL AND valid_until > valid_from)");

            migrationBuilder.AddForeignKey(
                name: "fk_tenants_plans_plan_id",
                schema: "platform",
                table: "tenants",
                column: "plan_id",
                principalSchema: "platform",
                principalTable: "plans",
                principalColumn: "id",
                onDelete: ReferentialAction.Restrict);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "fk_tenants_plans_plan_id",
                schema: "platform",
                table: "tenants");

            migrationBuilder.DropCheckConstraint(
                name: "ck_tenants_commercial_conditions_coherent",
                schema: "platform",
                table: "tenants");

            migrationBuilder.DropIndex(
                name: "ix_tenants_plan_id",
                schema: "platform",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "plan_id",
                schema: "platform",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "valid_from",
                schema: "platform",
                table: "tenants");

            migrationBuilder.DropColumn(
                name: "valid_until",
                schema: "platform",
                table: "tenants");

            migrationBuilder.DropTable(
                name: "plans",
                schema: "platform");
        }
    }
}
