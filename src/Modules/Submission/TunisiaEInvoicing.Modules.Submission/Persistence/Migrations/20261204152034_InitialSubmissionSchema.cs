using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TunisiaEInvoicing.Modules.Submission.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class InitialSubmissionSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "submission");

            migrationBuilder.CreateTable(
                name: "submissions",
                schema: "submission",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    invoice_id = table.Column<Guid>(type: "uuid", nullable: false),
                    state = table.Column<short>(type: "smallint", nullable: false),
                    attempt_count = table.Column<int>(type: "integer", nullable: false),
                    next_attempt_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false),
                    lease_expires_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    claim_token = table.Column<Guid>(type: "uuid", nullable: true),
                    last_error_code = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    created_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false),
                    updated_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_submissions", x => x.id);
                    table.CheckConstraint("CK_submissions_attempt_count", "attempt_count >= 0");
                    table.CheckConstraint("CK_submissions_inflight_lease", "state <> 2 OR (lease_expires_at IS NOT NULL AND claim_token IS NOT NULL)");
                    table.CheckConstraint("CK_submissions_state", "state IN (1, 2, 3, 4, 5)");
                });

            migrationBuilder.CreateIndex(
                name: "IX_submissions_state_schedule",
                schema: "submission",
                table: "submissions",
                columns: new[] { "state", "next_attempt_at", "lease_expires_at" });

            migrationBuilder.CreateIndex(
                name: "IX_submissions_tenant_id_invoice_id",
                schema: "submission",
                table: "submissions",
                columns: new[] { "tenant_id", "invoice_id" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "submissions",
                schema: "submission");
        }
    }
}
