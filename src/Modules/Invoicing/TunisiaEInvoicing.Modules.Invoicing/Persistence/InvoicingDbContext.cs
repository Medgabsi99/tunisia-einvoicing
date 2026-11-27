namespace TunisiaEInvoicing.Modules.Invoicing.Persistence;

using Microsoft.EntityFrameworkCore;
using TunisiaEInvoicing.Infrastructure.Shared;

internal sealed class InvoicingDbContext : DbContext
{
    private readonly ITenantContext _tenantContext;

    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<InvoiceLine> InvoiceLines => Set<InvoiceLine>();
    public DbSet<NumberSequenceEntity> NumberSequences => Set<NumberSequenceEntity>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<TenantProfile> TenantProfiles => Set<TenantProfile>();
    public DbSet<IdempotencyKeyEntity> IdempotencyKeys => Set<IdempotencyKeyEntity>();

    public InvoicingDbContext(
        DbContextOptions<InvoicingDbContext> options,
        ITenantContext tenantContext,
        IUnitOfWork? unitOfWork = null)
        : base(options)
    {
        _tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
        unitOfWork?.Enlist(this);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);

        modelBuilder.HasDefaultSchema("invoicing");
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(InvoicingDbContext).Assembly);

        // Multi-tenancy global query filters
        modelBuilder.Entity<Invoice>().HasQueryFilter(b => b.TenantId == _tenantContext.CurrentTenantId);
        modelBuilder.Entity<InvoiceLine>().HasQueryFilter(l => EF.Property<TenantId>(l, "TenantId") == _tenantContext.CurrentTenantId);
        modelBuilder.Entity<TenantProfile>().HasQueryFilter(p => p.TenantId == _tenantContext.CurrentTenantId);
        modelBuilder.Entity<IdempotencyKeyEntity>().HasQueryFilter(k => k.TenantId == _tenantContext.CurrentTenantId);
    }

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        foreach (var entry in ChangeTracker.Entries<InvoiceLine>())
        {
            if (entry.State == EntityState.Added)
            {
                entry.Property<TenantId>("TenantId").CurrentValue = _tenantContext.CurrentTenantId;
            }
        }

        return base.SaveChangesAsync(cancellationToken);
    }
}
