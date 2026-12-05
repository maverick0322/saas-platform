using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Saas.Platform.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddServiceDatabasePreparationEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "service_database_preparation_evidence",
                schema: "platform",
                columns: table => new
                {
                    operation_id = table.Column<Guid>(type: "uuid", nullable: false),
                    revision = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    confirmed_at_utc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_service_database_preparation_evidence", x => new { x.operation_id, x.revision });
                    table.ForeignKey(
                        name: "FK_service_database_preparation_evidence_tenant_provisioning_o~",
                        column: x => x.operation_id,
                        principalSchema: "platform",
                        principalTable: "tenant_provisioning_operations",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "service_database_preparation_evidence",
                schema: "platform");
        }
    }
}
