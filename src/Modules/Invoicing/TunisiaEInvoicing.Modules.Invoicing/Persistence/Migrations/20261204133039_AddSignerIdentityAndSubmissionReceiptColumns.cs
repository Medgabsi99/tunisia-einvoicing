using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace TunisiaEInvoicing.Modules.Invoicing.Persistence.Migrations
{
    /// <inheritdoc />
    internal partial class AddSignerIdentityAndSubmissionReceiptColumns : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_invoices_status_registered",
                schema: "invoicing",
                table: "invoices");

            migrationBuilder.AddColumn<string>(
                name: "signer_certificate_thumbprint",
                schema: "invoicing",
                table: "invoices",
                type: "character(64)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "signer_kind",
                schema: "invoicing",
                table: "invoices",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ttn_document_sha256",
                schema: "invoicing",
                table: "invoices",
                type: "character(64)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ttn_gateway_key_id",
                schema: "invoicing",
                table: "invoices",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ttn_receipt",
                schema: "invoicing",
                table: "invoices",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "ttn_registered_at",
                schema: "invoicing",
                table: "invoices",
                type: "timestamptz",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ttn_registration_reference",
                schema: "invoicing",
                table: "invoices",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ttn_rejection_code",
                schema: "invoicing",
                table: "invoices",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_invoices_receipt_rejection_exclusive",
                schema: "invoicing",
                table: "invoices",
                sql: "(ttn_registration_reference IS NULL AND ttn_document_sha256 IS NULL AND ttn_registered_at IS NULL AND ttn_receipt IS NULL AND ttn_gateway_key_id IS NULL) OR ttn_rejection_code IS NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_invoices_signer_certificate_thumbprint",
                schema: "invoicing",
                table: "invoices",
                sql: "signer_certificate_thumbprint IS NULL OR signer_certificate_thumbprint ~ '^[0-9A-Fa-f]{64}$'");

            migrationBuilder.AddCheckConstraint(
                name: "CK_invoices_signer_kind",
                schema: "invoicing",
                table: "invoices",
                sql: "signer_kind IS NULL OR signer_kind IN ('Issuer', 'AuthorisedPerson')");

            migrationBuilder.AddCheckConstraint(
                name: "CK_invoices_status_registered",
                schema: "invoicing",
                table: "invoices",
                sql: "status <> 5 OR ((ttn_reference IS NOT NULL AND ttn_countersigned_bytes IS NOT NULL AND seal_payload IS NOT NULL AND registered_at IS NOT NULL) OR (ttn_registration_reference IS NOT NULL AND ttn_document_sha256 IS NOT NULL AND ttn_registered_at IS NOT NULL AND ttn_receipt IS NOT NULL AND ttn_gateway_key_id IS NOT NULL AND registered_at IS NOT NULL))");

            migrationBuilder.AddCheckConstraint(
                name: "CK_invoices_ttn_document_sha256",
                schema: "invoicing",
                table: "invoices",
                sql: "ttn_document_sha256 IS NULL OR ttn_document_sha256 ~ '^[0-9A-Fa-f]{64}$'");

            migrationBuilder.AddCheckConstraint(
                name: "CK_invoices_ttn_receipt_max_bytes",
                schema: "invoicing",
                table: "invoices",
                sql: "ttn_receipt IS NULL OR octet_length(ttn_receipt) <= 8192");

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
            IF OLD.signer_certificate_thumbprint IS NOT NULL AND NEW.signer_certificate_thumbprint IS DISTINCT FROM OLD.signer_certificate_thumbprint THEN
                RAISE EXCEPTION 'Cannot overwrite signer_certificate_thumbprint on invoice %', OLD.id;
            END IF;
            IF OLD.signer_kind IS NOT NULL AND NEW.signer_kind IS DISTINCT FROM OLD.signer_kind THEN
                RAISE EXCEPTION 'Cannot overwrite signer_kind on invoice %', OLD.id;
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
            IF OLD.ttn_registration_reference IS NOT NULL AND NEW.ttn_registration_reference IS DISTINCT FROM OLD.ttn_registration_reference THEN
                RAISE EXCEPTION 'Cannot overwrite ttn_registration_reference on invoice %', OLD.id;
            END IF;
            IF OLD.ttn_document_sha256 IS NOT NULL AND NEW.ttn_document_sha256 IS DISTINCT FROM OLD.ttn_document_sha256 THEN
                RAISE EXCEPTION 'Cannot overwrite ttn_document_sha256 on invoice %', OLD.id;
            END IF;
            IF OLD.ttn_registered_at IS NOT NULL AND NEW.ttn_registered_at IS DISTINCT FROM OLD.ttn_registered_at THEN
                RAISE EXCEPTION 'Cannot overwrite ttn_registered_at on invoice %', OLD.id;
            END IF;
            IF OLD.ttn_receipt IS NOT NULL AND NEW.ttn_receipt IS DISTINCT FROM OLD.ttn_receipt THEN
                RAISE EXCEPTION 'Cannot overwrite ttn_receipt on invoice %', OLD.id;
            END IF;
            IF OLD.ttn_gateway_key_id IS NOT NULL AND NEW.ttn_gateway_key_id IS DISTINCT FROM OLD.ttn_gateway_key_id THEN
                RAISE EXCEPTION 'Cannot overwrite ttn_gateway_key_id on invoice %', OLD.id;
            END IF;
            IF OLD.rejected_at IS NOT NULL AND NEW.rejected_at IS DISTINCT FROM OLD.rejected_at THEN
                RAISE EXCEPTION 'Cannot overwrite rejected_at on invoice %', OLD.id;
            END IF;
            IF OLD.rejection_reason IS NOT NULL AND NEW.rejection_reason IS DISTINCT FROM OLD.rejection_reason THEN
                RAISE EXCEPTION 'Cannot overwrite rejection_reason on invoice %', OLD.id;
            END IF;
            IF OLD.ttn_rejection_code IS NOT NULL AND NEW.ttn_rejection_code IS DISTINCT FROM OLD.ttn_rejection_code THEN
                RAISE EXCEPTION 'Cannot overwrite ttn_rejection_code on invoice %', OLD.id;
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

        IF (NEW.signed_document_bytes IS DISTINCT FROM OLD.signed_document_bytes)
           OR (NEW.signed_at IS DISTINCT FROM OLD.signed_at)
           OR (NEW.signer_certificate_thumbprint IS DISTINCT FROM OLD.signer_certificate_thumbprint)
           OR (NEW.signer_kind IS DISTINCT FROM OLD.signer_kind) THEN
            IF NOT (OLD.status = 2 AND NEW.status = 3) THEN
                RAISE EXCEPTION 'Signing artifacts can only be set on Issued -> Signed transition (invoice %)', OLD.id;
            END IF;
        END IF;

        IF (NEW.ttn_registration_reference IS DISTINCT FROM OLD.ttn_registration_reference)
           OR (NEW.ttn_document_sha256 IS DISTINCT FROM OLD.ttn_document_sha256)
           OR (NEW.ttn_registered_at IS DISTINCT FROM OLD.ttn_registered_at)
           OR (NEW.ttn_receipt IS DISTINCT FROM OLD.ttn_receipt)
           OR (NEW.ttn_gateway_key_id IS DISTINCT FROM OLD.ttn_gateway_key_id) THEN
            IF NOT (
                OLD.status = 4 AND NEW.status = 5
                AND NEW.ttn_rejection_code IS NULL
                AND NEW.rejected_at IS NULL
                AND NEW.rejection_reason IS NULL
            ) THEN
                RAISE EXCEPTION 'Submission receipt artifacts can only be set on Submitted -> Registered transition (invoice %)', OLD.id;
            END IF;
        END IF;

        IF NEW.ttn_rejection_code IS DISTINCT FROM OLD.ttn_rejection_code THEN
            IF NOT (
                OLD.status = 4 AND NEW.status = 6
                AND NEW.ttn_registration_reference IS NULL
                AND NEW.ttn_document_sha256 IS NULL
                AND NEW.ttn_registered_at IS NULL
                AND NEW.ttn_receipt IS NULL
                AND NEW.ttn_gateway_key_id IS NULL
            ) THEN
                RAISE EXCEPTION 'Submission rejection code can only be set on Submitted -> Rejected transition (invoice %)', OLD.id;
            END IF;
        END IF;

        IF (NEW.ttn_receipt IS NOT NULL OR NEW.ttn_registration_reference IS NOT NULL OR NEW.ttn_document_sha256 IS NOT NULL OR NEW.ttn_registered_at IS NOT NULL OR NEW.ttn_gateway_key_id IS NOT NULL)
           AND NEW.ttn_rejection_code IS NOT NULL THEN
            RAISE EXCEPTION 'Cannot set both registration receipt and rejection code on invoice %', OLD.id;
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

            migrationBuilder.DropCheckConstraint(
                name: "CK_invoices_receipt_rejection_exclusive",
                schema: "invoicing",
                table: "invoices");

            migrationBuilder.DropCheckConstraint(
                name: "CK_invoices_signer_certificate_thumbprint",
                schema: "invoicing",
                table: "invoices");

            migrationBuilder.DropCheckConstraint(
                name: "CK_invoices_signer_kind",
                schema: "invoicing",
                table: "invoices");

            migrationBuilder.DropCheckConstraint(
                name: "CK_invoices_status_registered",
                schema: "invoicing",
                table: "invoices");

            migrationBuilder.DropCheckConstraint(
                name: "CK_invoices_ttn_document_sha256",
                schema: "invoicing",
                table: "invoices");

            migrationBuilder.DropCheckConstraint(
                name: "CK_invoices_ttn_receipt_max_bytes",
                schema: "invoicing",
                table: "invoices");

            migrationBuilder.DropColumn(
                name: "signer_certificate_thumbprint",
                schema: "invoicing",
                table: "invoices");

            migrationBuilder.DropColumn(
                name: "signer_kind",
                schema: "invoicing",
                table: "invoices");

            migrationBuilder.DropColumn(
                name: "ttn_document_sha256",
                schema: "invoicing",
                table: "invoices");

            migrationBuilder.DropColumn(
                name: "ttn_gateway_key_id",
                schema: "invoicing",
                table: "invoices");

            migrationBuilder.DropColumn(
                name: "ttn_receipt",
                schema: "invoicing",
                table: "invoices");

            migrationBuilder.DropColumn(
                name: "ttn_registered_at",
                schema: "invoicing",
                table: "invoices");

            migrationBuilder.DropColumn(
                name: "ttn_registration_reference",
                schema: "invoicing",
                table: "invoices");

            migrationBuilder.DropColumn(
                name: "ttn_rejection_code",
                schema: "invoicing",
                table: "invoices");

            migrationBuilder.AddCheckConstraint(
                name: "CK_invoices_status_registered",
                schema: "invoicing",
                table: "invoices",
                sql: "status <> 5 OR (ttn_reference IS NOT NULL AND ttn_countersigned_bytes IS NOT NULL AND seal_payload IS NOT NULL AND registered_at IS NOT NULL)");
        }
    }
}
