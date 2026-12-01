using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Saas.Platform.Api.Persistence.Migrations
{
    /// <inheritdoc />
    public partial class AddClinicalEncryptionKeyEvidence : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<byte[]>(
                name: "clinical_encryption_key_fingerprint",
                schema: "platform",
                table: "tenant_provisioning_operations",
                type: "bytea",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "clinical_encryption_key_version",
                schema: "platform",
                table: "tenant_provisioning_operations",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "ck_tenant_provisioning_operations_clinical_key_evidence",
                schema: "platform",
                table: "tenant_provisioning_operations",
                sql: "(clinical_encryption_key_version IS NULL AND clinical_encryption_key_fingerprint IS NULL) OR (clinical_encryption_key_version IS NOT NULL AND clinical_encryption_key_version >= 1 AND clinical_encryption_key_version <= 4294967295 AND clinical_encryption_key_fingerprint IS NOT NULL AND octet_length(clinical_encryption_key_fingerprint) = 32)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "ck_tenant_provisioning_operations_clinical_key_evidence",
                schema: "platform",
                table: "tenant_provisioning_operations");

            migrationBuilder.DropColumn(
                name: "clinical_encryption_key_fingerprint",
                schema: "platform",
                table: "tenant_provisioning_operations");

            migrationBuilder.DropColumn(
                name: "clinical_encryption_key_version",
                schema: "platform",
                table: "tenant_provisioning_operations");
        }
    }
}
