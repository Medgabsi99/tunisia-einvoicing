namespace TunisiaEInvoicing.Modules.Invoicing.Persistence.Configurations;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

internal sealed class InvoiceLineConfiguration : IEntityTypeConfiguration<InvoiceLine>
{
    public void Configure(EntityTypeBuilder<InvoiceLine> builder)
    {
        builder.ToTable("invoice_lines", t =>
        {
            t.HasCheckConstraint("CK_invoice_lines_quantity", "quantity > 0");
            t.HasCheckConstraint("CK_invoice_lines_unit_price", "unit_price_excl_tax >= 0");
            t.HasCheckConstraint("CK_invoice_lines_vat_rate", "vat_rate >= 0");
        });

        builder.HasKey(x => x.Id);

        builder.Property(x => x.Id)
            .HasColumnName("id");

        builder.Property<InvoiceId>("InvoiceId")
            .HasConversion(id => id.Value, val => new InvoiceId(val))
            .HasColumnName("invoice_id")
            .IsRequired();

        builder.Property<TenantId>("TenantId")
            .HasConversion(id => id.Value, val => new TenantId(val))
            .HasColumnName("tenant_id")
            .IsRequired();

        builder.Property(x => x.Description)
            .HasColumnName("description")
            .HasMaxLength(500)
            .IsRequired();

        builder.Property(x => x.Quantity)
            .HasColumnName("quantity")
            .HasPrecision(18, 3)
            .IsRequired();

        builder.Property(x => x.UnitPriceExclTax)
            .HasColumnName("unit_price_excl_tax")
            .HasPrecision(18, 3)
            .IsRequired();

        builder.Property(x => x.VatRate)
            .HasColumnName("vat_rate")
            .HasPrecision(18, 3)
            .IsRequired();
    }
}
