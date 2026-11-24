namespace TunisiaEInvoicing.Modules.Taxation.Persistence;

using Microsoft.EntityFrameworkCore;
using TunisiaEInvoicing.Infrastructure.Shared;

internal sealed class TaxationDbContext : DbContext
{
    public DbSet<VatRateEntity> VatRates => Set<VatRateEntity>();
    public DbSet<FiscalStampEntity> FiscalStamps => Set<FiscalStampEntity>();

    public TaxationDbContext(DbContextOptions<TaxationDbContext> options, IUnitOfWork? unitOfWork = null)
        : base(options)
    {
        unitOfWork?.Enlist(this);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("taxation");

        modelBuilder.Entity<VatRateEntity>(b =>
        {
            b.ToTable("vat_rates");
            b.HasKey(x => x.Id);

            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.Rate).HasColumnName("rate").HasPrecision(5, 4).IsRequired();
            b.Property(x => x.Category).HasColumnName("category").HasMaxLength(50).IsRequired();
            b.Property(x => x.EffectiveFrom).HasColumnName("effective_from").HasColumnType("date").IsRequired();
            b.Property(x => x.EffectiveTo).HasColumnName("effective_to").HasColumnType("date");

            b.HasIndex(x => new { x.Category, x.EffectiveFrom })
                .HasDatabaseName("IX_vat_rates_category_effective_from");
        });

        modelBuilder.Entity<FiscalStampEntity>(b =>
        {
            b.ToTable("fiscal_stamps");
            b.HasKey(x => x.Id);

            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.Amount).HasColumnName("amount").HasPrecision(18, 3).IsRequired();
            b.Property(x => x.EffectiveFrom).HasColumnName("effective_from").HasColumnType("date").IsRequired();
            b.Property(x => x.EffectiveTo).HasColumnName("effective_to").HasColumnType("date");

            b.HasIndex(x => x.EffectiveFrom)
                .HasDatabaseName("IX_fiscal_stamps_effective_from");
        });
    }
}
