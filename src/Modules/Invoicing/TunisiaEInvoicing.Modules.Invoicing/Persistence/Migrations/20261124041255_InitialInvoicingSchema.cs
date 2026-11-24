using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TunisiaEInvoicing.Modules.Invoicing.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class InitialInvoicingSchema : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.EnsureSchema(
                name: "invoicing");

            migrationBuilder.CreateTable(
                name: "invoices",
                schema: "invoicing",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    kind = table.Column<short>(type: "smallint", nullable: false),
                    status = table.Column<short>(type: "smallint", nullable: false),
                    number = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    issue_date = table.Column<DateOnly>(type: "date", nullable: false),
                    issued_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    signed_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    submitted_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    registered_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    rejected_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true),
                    supplier_matricule_fiscal = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    customer_name = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    customer_address = table.Column<string>(type: "character varying(250)", maxLength: 250, nullable: false),
                    customer_matricule_fiscal = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: true),
                    original_invoice_number = table.Column<string>(type: "character varying(50)", maxLength: 50, nullable: true),
                    line_results = table.Column<string>(type: "jsonb", nullable: true),
                    vat_summaries = table.Column<string>(type: "jsonb", nullable: true),
                    total_excl_tax = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: true),
                    total_vat = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: true),
                    fiscal_stamp = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: true),
                    total_payable = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: true),
                    content_hash = table.Column<string>(type: "character(64)", nullable: true),
                    rejection_reason = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: true),
                    signed_document_bytes = table.Column<byte[]>(type: "bytea", nullable: true),
                    ttn_countersigned_bytes = table.Column<byte[]>(type: "bytea", nullable: true),
                    ttn_reference = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    seal_payload = table.Column<byte[]>(type: "bytea", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_invoices", x => x.id);
                    table.CheckConstraint("CK_invoices_kind", "kind IN (1, 2)");
                    table.CheckConstraint("CK_invoices_kind_original_number", "(kind = 1 AND original_invoice_number IS NULL) OR (kind = 2 AND original_invoice_number IS NOT NULL)");
                    table.CheckConstraint("CK_invoices_status", "status IN (1, 2, 3, 4, 5, 6)");
                    table.CheckConstraint("CK_invoices_status_issued", "status < 2 OR (number IS NOT NULL AND content_hash IS NOT NULL AND issued_at IS NOT NULL)");
                    table.CheckConstraint("CK_invoices_status_registered", "status <> 5 OR (ttn_reference IS NOT NULL AND ttn_countersigned_bytes IS NOT NULL AND seal_payload IS NOT NULL AND registered_at IS NOT NULL)");
                });

            migrationBuilder.CreateTable(
                name: "invoice_lines",
                schema: "invoicing",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    description = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    quantity = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: false),
                    unit_price_excl_tax = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: false),
                    vat_rate = table.Column<decimal>(type: "numeric(18,3)", precision: 18, scale: 3, nullable: false),
                    invoice_id = table.Column<Guid>(type: "uuid", nullable: false),
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_invoice_lines", x => x.id);
                    table.CheckConstraint("CK_invoice_lines_quantity", "quantity > 0");
                    table.CheckConstraint("CK_invoice_lines_unit_price", "unit_price_excl_tax >= 0");
                    table.CheckConstraint("CK_invoice_lines_vat_rate", "vat_rate >= 0");
                    table.ForeignKey(
                        name: "FK_invoice_lines_invoices_invoice_id",
                        column: x => x.invoice_id,
                        principalSchema: "invoicing",
                        principalTable: "invoices",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_invoice_lines_invoice_id",
                schema: "invoicing",
                table: "invoice_lines",
                column: "invoice_id");

            migrationBuilder.CreateIndex(
                name: "IX_invoices_tenant_id_number",
                schema: "invoicing",
                table: "invoices",
                columns: new[] { "tenant_id", "number" },
                unique: true,
                filter: "number IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "invoice_lines",
                schema: "invoicing");

            migrationBuilder.DropTable(
                name: "invoices",
                schema: "invoicing");
        }
    }
}
