namespace TunisiaEInvoicing.Modules.Audit.Persistence;

using Microsoft.EntityFrameworkCore;
using TunisiaEInvoicing.Infrastructure.Shared;

internal sealed class AuditDbContext : DbContext
{
    private readonly ITenantContext? _tenantContext;

    public Guid? CurrentTenantId => _tenantContext?.CurrentTenantId.Value;

    public DbSet<AuditLogEntry> AuditLogs => Set<AuditLogEntry>();

    public AuditDbContext(
        DbContextOptions<AuditDbContext> options,
        IUnitOfWork? unitOfWork = null,
        ITenantContext? tenantContext = null)
        : base(options)
    {
        _tenantContext = tenantContext;
        unitOfWork?.Enlist(this);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("audit");

        modelBuilder.Entity<AuditLogEntry>(b =>
        {
            b.ToTable("audit_logs");
            b.HasKey(x => x.Id);

            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.TenantId).HasColumnName("tenant_id").IsRequired();
            b.Property(x => x.EntityType).HasColumnName("entity_type").HasMaxLength(100).IsRequired();
            b.Property(x => x.EntityId).HasColumnName("entity_id").HasMaxLength(100).IsRequired();
            b.Property(x => x.Action).HasColumnName("action").HasMaxLength(100).IsRequired();
            b.Property(x => x.Details).HasColumnName("details");
            b.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz").IsRequired();

            b.HasIndex(x => new { x.TenantId, x.CreatedAt })
                .HasDatabaseName("IX_audit_logs_tenant_id_created_at");

            b.HasQueryFilter(e => CurrentTenantId == null || e.TenantId == CurrentTenantId);
        });
    }
}
