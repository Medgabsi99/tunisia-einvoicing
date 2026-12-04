namespace TunisiaEInvoicing.Modules.Invoicing.Persistence.Configurations;

using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TunisiaEInvoicing.Modules.Taxation.Contracts;

internal sealed class InvoiceConfiguration : IEntityTypeConfiguration<Invoice>
{
    public void Configure(EntityTypeBuilder<Invoice> builder)
    {
        builder.ToTable("invoices", t =>
        {
            t.HasCheckConstraint("CK_invoices_kind", "kind IN (1, 2)");
            t.HasCheckConstraint("CK_invoices_status", "status IN (1, 2, 3, 4, 5, 6)");
            t.HasCheckConstraint("CK_invoices_kind_original_number",
                "(kind = 1 AND original_invoice_number IS NULL) OR (kind = 2 AND original_invoice_number IS NOT NULL)");
            t.HasCheckConstraint("CK_invoices_status_issued",
                "status < 2 OR (number IS NOT NULL AND content_hash IS NOT NULL AND issued_at IS NOT NULL)");
            t.HasCheckConstraint("CK_invoices_status_registered",
                "status <> 5 OR ((ttn_reference IS NOT NULL AND ttn_countersigned_bytes IS NOT NULL AND seal_payload IS NOT NULL AND registered_at IS NOT NULL) OR (ttn_registration_reference IS NOT NULL AND ttn_document_sha256 IS NOT NULL AND ttn_registered_at IS NOT NULL AND ttn_receipt IS NOT NULL AND ttn_gateway_key_id IS NOT NULL AND registered_at IS NOT NULL))");
            t.HasCheckConstraint("CK_invoices_status_rejected",
                "status <> 6 OR (rejected_at IS NOT NULL AND (rejection_reason IS NOT NULL OR ttn_rejection_code IS NOT NULL))");
            t.HasCheckConstraint("CK_invoices_signer_certificate_thumbprint",
                "signer_certificate_thumbprint IS NULL OR signer_certificate_thumbprint ~ '^[0-9A-Fa-f]{64}$'");
            t.HasCheckConstraint("CK_invoices_signer_kind",
                "signer_kind IS NULL OR signer_kind IN ('Issuer', 'AuthorisedPerson')");
            t.HasCheckConstraint("CK_invoices_ttn_document_sha256",
                "ttn_document_sha256 IS NULL OR ttn_document_sha256 ~ '^[0-9A-Fa-f]{64}$'");
            t.HasCheckConstraint("CK_invoices_ttn_receipt_max_bytes",
                "ttn_receipt IS NULL OR octet_length(ttn_receipt) <= 8192");
            t.HasCheckConstraint("CK_invoices_receipt_rejection_exclusive",
                "(ttn_registration_reference IS NULL AND ttn_document_sha256 IS NULL AND ttn_registered_at IS NULL AND ttn_receipt IS NULL AND ttn_gateway_key_id IS NULL) OR ttn_rejection_code IS NULL");
        });

        builder.HasKey(x => x.Id);

        builder.Property(x => x.Id)
            .HasConversion(id => id.Value, val => new InvoiceId(val))
            .HasColumnName("id");

        builder.Property(x => x.TenantId)
            .HasConversion(id => id.Value, val => new TenantId(val))
            .HasColumnName("tenant_id")
            .IsRequired();

        // Optimistic concurrency token via PostgreSQL system column xmin
        builder.Property<uint>("xmin")
            .HasColumnName("xmin")
            .HasColumnType("xid")
            .IsRowVersion();

        builder.Property(x => x.Kind)
            .HasColumnName("kind")
            .HasColumnType("smallint")
            .IsRequired();

        builder.Property(x => x.Status)
            .HasColumnName("status")
            .HasColumnType("smallint")
            .IsRequired();

        builder.Property(x => x.Number)
            .HasConversion(
                num => num != null ? num.Value : null,
                str => str != null ? InvoiceNumber.Parse(str) : null)
            .HasColumnName("number")
            .HasMaxLength(50);

        builder.Property(x => x.OriginalInvoiceNumber)
            .HasConversion(
                num => num != null ? num.Value : null,
                str => str != null ? InvoiceNumber.Parse(str) : null)
            .HasColumnName("original_invoice_number")
            .HasMaxLength(50);

        builder.Property(x => x.IssueDate)
            .HasColumnName("issue_date")
            .HasColumnType("date");

        builder.Property(x => x.IssuedAt)
            .HasColumnName("issued_at")
            .HasColumnType("timestamptz");

        builder.Property(x => x.SignedAt)
            .HasColumnName("signed_at")
            .HasColumnType("timestamptz");

        builder.Property(x => x.SubmittedAt)
            .HasColumnName("submitted_at")
            .HasColumnType("timestamptz");

        builder.Property(x => x.RegisteredAt)
            .HasColumnName("registered_at")
            .HasColumnType("timestamptz");

        builder.Property(x => x.RejectedAt)
            .HasColumnName("rejected_at")
            .HasColumnType("timestamptz");

        builder.Property(x => x.SupplierMatriculeFiscal)
            .HasColumnName("supplier_matricule_fiscal")
            .HasMaxLength(20)
            .IsRequired();

        builder.Property(x => x.SupplierLegalName)
            .HasColumnName("supplier_legal_name")
            .HasMaxLength(200);

        builder.Property(x => x.SupplierAddress)
            .HasColumnName("supplier_address")
            .HasMaxLength(300);

        builder.Property(x => x.ContentHash)
            .HasColumnName("content_hash")
            .HasColumnType("character(64)");

        builder.Property(x => x.SignerCertificateThumbprint)
            .HasColumnName("signer_certificate_thumbprint")
            .HasColumnType("character(64)");

        builder.Property(x => x.SignerKind)
            .HasColumnName("signer_kind")
            .HasMaxLength(32);

        builder.Property(x => x.TtnRegistrationReference)
            .HasColumnName("ttn_registration_reference")
            .HasMaxLength(100);

        builder.Property(x => x.TtnDocumentSha256)
            .HasColumnName("ttn_document_sha256")
            .HasColumnType("character(64)");

        builder.Property(x => x.TtnRegisteredAt)
            .HasColumnName("ttn_registered_at")
            .HasColumnType("timestamptz");

        builder.Property(x => x.TtnReceipt)
            .HasColumnName("ttn_receipt")
            .HasColumnType("text");

        builder.Property(x => x.TtnGatewayKeyId)
            .HasColumnName("ttn_gateway_key_id")
            .HasMaxLength(128);

        builder.Property(x => x.TtnRejectionCode)
            .HasColumnName("ttn_rejection_code")
            .HasMaxLength(128);

        builder.Property(x => x.RejectionReason)
            .HasColumnName("rejection_reason")
            .HasMaxLength(500);

        builder.Property(x => x.SignedDocumentBytes)
            .HasField("_signedDocumentBytes")
            .HasColumnName("signed_document_bytes")
            .HasColumnType("bytea");

        builder.Property(x => x.TtnCounterSignedBytes)
            .HasField("_ttnCounterSignedBytes")
            .HasColumnName("ttn_countersigned_bytes")
            .HasColumnType("bytea");

        builder.Property(x => x.TtnReference)
            .HasField("_ttnReference")
            .HasColumnName("ttn_reference")
            .HasMaxLength(100);

        builder.Property(x => x.SealPayload)
            .HasField("_sealPayload")
            .HasColumnName("seal_payload")
            .HasColumnType("bytea");

        // Owned Customer
        builder.OwnsOne(x => x.Customer, cb =>
        {
            cb.Property(c => c.Name).HasColumnName("customer_name").HasMaxLength(200).IsRequired();
            cb.Property(c => c.Address).HasColumnName("customer_address").HasMaxLength(250).IsRequired();
            cb.Property(c => c.MatriculeFiscal).HasColumnName("customer_matricule_fiscal").HasMaxLength(20);
        });

        // Owned Totals
        builder.OwnsOne(x => x.Totals, tb =>
        {
            tb.Property(t => t.TotalExclTax).HasColumnName("total_excl_tax").HasPrecision(18, 3);
            tb.Property(t => t.TotalVat).HasColumnName("total_vat").HasPrecision(18, 3);
            tb.Property(t => t.FiscalStamp).HasColumnName("fiscal_stamp").HasPrecision(18, 3);
            tb.Property(t => t.TotalPayable).HasColumnName("total_payable").HasPrecision(18, 3);

            tb.Property(t => t.LineResults)
                .HasColumnName("line_results")
                .HasColumnType("jsonb")
                .HasConversion(
                    v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                    v => JsonSerializer.Deserialize<IReadOnlyList<TaxLineResult>>(v, (JsonSerializerOptions?)null) ?? Array.Empty<TaxLineResult>());

            tb.Property(t => t.VatSummaries)
                .HasColumnName("vat_summaries")
                .HasColumnType("jsonb")
                .HasConversion(
                    v => JsonSerializer.Serialize(v, (JsonSerializerOptions?)null),
                    v => JsonSerializer.Deserialize<IReadOnlyList<VatRateSummary>>(v, (JsonSerializerOptions?)null) ?? Array.Empty<VatRateSummary>());
        });

        // Lines collection with navigation backing field
        builder.HasMany(x => x.Lines)
            .WithOne()
            .HasForeignKey("InvoiceId")
            .IsRequired()
            .OnDelete(DeleteBehavior.Cascade);

        builder.Navigation(x => x.Lines)
            .UsePropertyAccessMode(PropertyAccessMode.Field);

        builder.Ignore(x => x.DomainEvents);

        // Gapless sequential numbering partial unique index per tenant
        builder.HasIndex(x => new { x.TenantId, x.Number })
            .IsUnique()
            .HasFilter("number IS NOT NULL")
            .HasDatabaseName("IX_invoices_tenant_id_number");

        // Index on tenant_id and original_invoice_number for cumulative credit-note checks
        builder.HasIndex(x => new { x.TenantId, x.OriginalInvoiceNumber })
            .HasDatabaseName("IX_invoices_tenant_id_original_invoice_number");
    }
}
