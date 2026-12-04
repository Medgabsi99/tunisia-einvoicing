using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TunisiaEInvoicing.Modules.Invoicing.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class TightenRejectedStatusCheckConstraint : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddCheckConstraint(
                name: "CK_invoices_status_rejected",
                schema: "invoicing",
                table: "invoices",
                sql: "status <> 6 OR (rejected_at IS NOT NULL AND (rejection_reason IS NOT NULL OR ttn_rejection_code IS NOT NULL))");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_invoices_status_rejected",
                schema: "invoicing",
                table: "invoices");
        }
    }
}
