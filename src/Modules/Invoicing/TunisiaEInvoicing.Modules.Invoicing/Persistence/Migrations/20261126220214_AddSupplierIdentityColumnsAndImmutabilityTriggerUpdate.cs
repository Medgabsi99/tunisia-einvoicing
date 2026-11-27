using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TunisiaEInvoicing.Modules.Invoicing.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class AddSupplierIdentityColumnsAndImmutabilityTriggerUpdate : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "supplier_address",
                schema: "invoicing",
                table: "invoices",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "supplier_legal_name",
                schema: "invoicing",
                table: "invoices",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.Sql(@"
CREATE OR REPLACE FUNCTION invoicing.prevent_invoice_tampering()
RETURNS TRIGGER AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        IF OLD.status <> 1 THEN
            RAISE EXCEPTION 'Cannot delete non-draft invoice % with status %', OLD.id, OLD.status;
        END IF;
        RETURN OLD;
    END IF;

    IF TG_OP = 'UPDATE' THEN
        IF OLD.status <> 1 THEN
            IF (NEW.tenant_id IS DISTINCT FROM OLD.tenant_id)
               OR (NEW.kind IS DISTINCT FROM OLD.kind)
               OR (NEW.number IS DISTINCT FROM OLD.number)
               OR (NEW.original_invoice_number IS DISTINCT FROM OLD.original_invoice_number)
               OR (NEW.issue_date IS DISTINCT FROM OLD.issue_date)
               OR (NEW.supplier_matricule_fiscal IS DISTINCT FROM OLD.supplier_matricule_fiscal)
               OR (NEW.supplier_legal_name IS DISTINCT FROM OLD.supplier_legal_name)
               OR (NEW.supplier_address IS DISTINCT FROM OLD.supplier_address)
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
");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql(@"
CREATE OR REPLACE FUNCTION invoicing.prevent_invoice_tampering()
RETURNS TRIGGER AS $$
BEGIN
    IF TG_OP = 'DELETE' THEN
        IF OLD.status <> 1 THEN
            RAISE EXCEPTION 'Cannot delete non-draft invoice % with status %', OLD.id, OLD.status;
        END IF;
        RETURN OLD;
    END IF;

    IF TG_OP = 'UPDATE' THEN
        IF OLD.status <> 1 THEN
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
");

            migrationBuilder.DropColumn(
                name: "supplier_address",
                schema: "invoicing",
                table: "invoices");

            migrationBuilder.DropColumn(
                name: "supplier_legal_name",
                schema: "invoicing",
                table: "invoices");
        }
    }
}
