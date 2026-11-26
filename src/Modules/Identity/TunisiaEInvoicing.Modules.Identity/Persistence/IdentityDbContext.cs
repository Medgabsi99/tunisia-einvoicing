namespace TunisiaEInvoicing.Modules.Identity.Persistence;

using Microsoft.EntityFrameworkCore;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Identity.Domain;

internal sealed class IdentityDbContext : DbContext
{
    private readonly ITenantContext? _tenantContext;

    public TenantId? CurrentTenantId => _tenantContext?.CurrentTenantId;

    public DbSet<User> Users => Set<User>();

    public IdentityDbContext(
        DbContextOptions<IdentityDbContext> options,
        IUnitOfWork? unitOfWork = null,
        ITenantContext? tenantContext = null)
        : base(options)
    {
        _tenantContext = tenantContext;
        unitOfWork?.Enlist(this);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("identity");
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(IdentityDbContext).Assembly);

        // Multi-tenancy global query filter (ADR 0004 & ADR 0005)
        // Login bypasses this filter explicitly via AuthenticationService calling .IgnoreQueryFilters()
        modelBuilder.Entity<User>().HasQueryFilter(u =>
            CurrentTenantId == null || u.TenantId == CurrentTenantId);
    }
}
