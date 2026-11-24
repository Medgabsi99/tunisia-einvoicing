using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TunisiaEInvoicing.Modules.Invoicing.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class AddGaplessNumberingOutboxAndImmutability : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "number_sequences",
                schema: "invoicing",
                columns: table => new
                {
                    tenant_id = table.Column<Guid>(type: "uuid", nullable: false),
                    series = table.Column<string>(type: "character varying(10)", maxLength: 10, nullable: false),
                    fiscal_year = table.Column<int>(type: "integer", nullable: false),
                    last_value = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_number_sequences", x => new { x.tenant_id, x.series, x.fiscal_year });
                });

            migrationBuilder.CreateTable(
                name: "outbox_messages",
                schema: "invoicing",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "uuid", nullable: false),
                    occurred_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: false),
                    type = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    payload = table.Column<string>(type: "jsonb", nullable: false),
                    processed_at = table.Column<DateTimeOffset>(type: "timestamptz", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outbox_messages", x => x.id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_invoices_tenant_id_original_invoice_number",
                schema: "invoicing",
                table: "invoices",
                columns: new[] { "tenant_id", "original_invoice_number" });

            migrationBuilder.CreateIndex(
                name: "IX_outbox_messages_processed_at_occurred_at",
                schema: "invoicing",
                table: "outbox_messages",
                columns: new[] { "processed_at", "occurred_at" });

            // PostgreSQL triggers enforcing DB-level immutability (ADR 0003)
            migrationBuilder.Sql(@"
CREATE OR REPLACE FUNCTION invoicing.prevent_invoice_tampering()
RETURNS TRIGGER AS $$
BEGIN
    -- 1. DELETE rejected when OLD.status <> 1 (Draft)
    IF TG_OP = 'DELETE' THEN
        IF OLD.status <> 1 THEN
            RAISE EXCEPTION 'Cannot delete non-draft invoice % with status %', OLD.id, OLD.status;
        END IF;
        RETURN OLD;
    END IF;

    -- 2. UPDATE checks
    IF TG_OP = 'UPDATE' THEN
        -- When modifying an invoice that was already non-draft (or attempting to alter sealed columns):
        IF OLD.status <> 1 THEN
            -- A. Business columns must be unchanged
            IF (NEW.tenant_id IS DISTINCT FROM OLD.tenant_id)
               OR (NEW.kind IS DISTINCT FROM OLD.kind)
               OR (NEW.number IS DISTINCT FROM OLD.number)
               OR (NEW.original_invoice_number IS DISTINCT FROM OLD.original_invoice_number)
               OR (NEW.issue_date IS DISTINCT FROM OLD.issue_date)
               OR (NEW.supplier_matricule_fiscal IS DISTINCT FROM OLD.supplier_matricule_fiscal)
               OR (NEW.customer_name IS DISTINCT FROM OLD.customer_name)
               OR (NEW.customer_address IS DISTINCT FROM OLD.customer_address)
               OR (NEW.customer_matricule_fiscal IS DISTINCT FROM OLD.customer_matricule_fiscal)
               OR (NEW.total_excl_tax IS DISTINCT FROM OLD.total_excl_tax)
               OR (NEW.total_vat IS DISTINCT FROM OLD.total_vat)
               OR (NEW.fiscal_stamp IS DISTINCT FROM OLD.fiscal_stamp)
               OR (NEW.total_payable IS DISTINCT FROM OLD.total_payable)
               OR (NEW.line_results::text IS DISTINCT FROM OLD.line_results::text)
               OR (NEW.vat_summaries::text IS DISTINCT FROM OLD.vat_summaries::text)
               OR (NEW.content_hash IS DISTINCT FROM OLD.content_hash)
               OR (NEW.issued_at IS DISTINCT FROM OLD.issued_at) THEN
                RAISE EXCEPTION 'Cannot modify sealed business columns of non-draft invoice % (status %)', OLD.id, OLD.status;
            END IF;

            -- B. Write-once columns may change only from NULL to a value
            IF OLD.signed_document_bytes IS NOT NULL AND NEW.signed_document_bytes IS DISTINCT FROM OLD.signed_document_bytes THEN
                RAISE EXCEPTION 'Cannot overwrite signed_document_bytes on invoice %', OLD.id;
            END IF;
            IF OLD.signed_at IS NOT NULL AND NEW.signed_at IS DISTINCT FROM OLD.signed_at THEN
                RAISE EXCEPTION 'Cannot overwrite signed_at on invoice %', OLD.id;
            END IF;
            IF OLD.submitted_at IS NOT NULL AND NEW.submitted_at IS DISTINCT FROM OLD.submitted_at THEN
                RAISE EXCEPTION 'Cannot overwrite submitted_at on invoice %', OLD.id;
            END IF;
            IF OLD.ttn_countersigned_bytes IS NOT NULL AND NEW.ttn_countersigned_bytes IS DISTINCT FROM OLD.ttn_countersigned_bytes THEN
                RAISE EXCEPTION 'Cannot overwrite ttn_countersigned_bytes on invoice %', OLD.id;
            END IF;
            IF OLD.ttn_reference IS NOT NULL AND NEW.ttn_reference IS DISTINCT FROM OLD.ttn_reference THEN
                RAISE EXCEPTION 'Cannot overwrite ttn_reference on invoice %', OLD.id;
            END IF;
            IF OLD.seal_payload IS NOT NULL AND NEW.seal_payload IS DISTINCT FROM OLD.seal_payload THEN
                RAISE EXCEPTION 'Cannot overwrite seal_payload on invoice %', OLD.id;
            END IF;
            IF OLD.registered_at IS NOT NULL AND NEW.registered_at IS DISTINCT FROM OLD.registered_at THEN
                RAISE EXCEPTION 'Cannot overwrite registered_at on invoice %', OLD.id;
            END IF;
            IF OLD.rejected_at IS NOT NULL AND NEW.rejected_at IS DISTINCT FROM OLD.rejected_at THEN
                RAISE EXCEPTION 'Cannot overwrite rejected_at on invoice %', OLD.id;
            END IF;
            IF OLD.rejection_reason IS NOT NULL AND NEW.rejection_reason IS DISTINCT FROM OLD.rejection_reason THEN
                RAISE EXCEPTION 'Cannot overwrite rejection_reason on invoice %', OLD.id;
            END IF;
        END IF;

        -- C. Status progression: legal transitions only
        -- Draft(1)->Issued(2), Issued(2)->Signed(3), Signed(3)->Submitted(4), Submitted(4)->Registered(5), Submitted(4)->Rejected(6)
        IF NEW.status <> OLD.status THEN
            IF NOT (
                (OLD.status = 1 AND NEW.status = 2) OR
                (OLD.status = 2 AND NEW.status = 3) OR
                (OLD.status = 3 AND NEW.status = 4) OR
                (OLD.status = 4 AND (NEW.status = 5 OR NEW.status = 6))
            ) THEN
                RAISE EXCEPTION 'Illegal status transition from % to % on invoice %', OLD.status, NEW.status, OLD.id;
            END IF;
        END IF;

        RETURN NEW;
    END IF;

    RETURN NULL;
END;
$$ LANGUAGE plpgsql;

CREATE OR REPLACE FUNCTION invoicing.prevent_invoice_line_tampering()
RETURNS TRIGGER AS $$
DECLARE
    v_parent_status smallint;
    v_invoice_id uuid;
BEGIN
    IF TG_OP = 'DELETE' THEN
        v_invoice_id := OLD.invoice_id;
    ELSE
        v_invoice_id := NEW.invoice_id;
    END IF;

    SELECT status INTO v_parent_status FROM invoicing.invoices WHERE id = v_invoice_id;

    IF v_parent_status IS NOT NULL AND v_parent_status <> 1 THEN
        RAISE EXCEPTION 'Cannot % invoice_lines for non-draft parent invoice % (parent status %)', TG_OP, v_invoice_id, v_parent_status;
    END IF;

    IF TG_OP = 'DELETE' THEN
        RETURN OLD;
    ELSE
        RETURN NEW;
    END IF;
END;
$$ LANGUAGE plpgsql;

CREATE TRIGGER trg_invoices_immutability
BEFORE UPDATE OR DELETE ON invoicing.invoices
FOR EACH ROW
EXECUTE FUNCTION invoicing.prevent_invoice_tampering();

CREATE TRIGGER trg_invoice_lines_draft_only
BEFORE INSERT OR UPDATE OR DELETE ON invoicing.invoice_lines
FOR EACH ROW
EXECUTE FUNCTION invoicing.prevent_invoice_line_tampering();
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
DROP TRIGGER IF EXISTS trg_invoice_lines_draft_only ON invoicing.invoice_lines;
DROP TRIGGER IF EXISTS trg_invoices_immutability ON invoicing.invoices;
DROP FUNCTION IF EXISTS invoicing.prevent_invoice_line_tampering();
DROP FUNCTION IF EXISTS invoicing.prevent_invoice_tampering();
");

            migrationBuilder.DropTable(
                name: "number_sequences",
                schema: "invoicing");

            migrationBuilder.DropTable(
                name: "outbox_messages",
                schema: "invoicing");

            migrationBuilder.DropIndex(
                name: "IX_invoices_tenant_id_original_invoice_number",
                schema: "invoicing",
                table: "invoices");
        }
    }
}
