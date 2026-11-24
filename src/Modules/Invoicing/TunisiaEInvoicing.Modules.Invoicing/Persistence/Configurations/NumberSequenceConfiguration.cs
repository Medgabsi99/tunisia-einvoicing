namespace TunisiaEInvoicing.Modules.Invoicing.Persistence.Configurations;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

internal sealed class NumberSequenceConfiguration : IEntityTypeConfiguration<NumberSequenceEntity>
{
    public void Configure(EntityTypeBuilder<NumberSequenceEntity> builder)
    {
        builder.ToTable("number_sequences");

        builder.HasKey(x => new { x.TenantId, x.Series, x.FiscalYear });

        builder.Property(x => x.TenantId)
            .HasColumnName("tenant_id")
            .IsRequired();

        builder.Property(x => x.Series)
            .HasColumnName("series")
            .HasMaxLength(10)
            .IsRequired();

        builder.Property(x => x.FiscalYear)
            .HasColumnName("fiscal_year")
            .IsRequired();

        builder.Property(x => x.LastValue)
            .HasColumnName("last_value")
            .IsRequired();
    }
}
