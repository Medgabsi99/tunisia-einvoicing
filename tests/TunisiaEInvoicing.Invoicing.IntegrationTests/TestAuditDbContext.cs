namespace TunisiaEInvoicing.Invoicing.IntegrationTests;

using Microsoft.EntityFrameworkCore;
using TunisiaEInvoicing.Infrastructure.Shared;

internal sealed record TestAuditLog(Guid Id, Guid TenantId, string Action, DateTimeOffset CreatedAt);

internal sealed class TestAuditDbContext : DbContext
{
    public DbSet<TestAuditLog> AuditLogs => Set<TestAuditLog>();

    public TestAuditDbContext(DbContextOptions<TestAuditDbContext> options, IUnitOfWork unitOfWork)
        : base(options)
    {
        unitOfWork?.Enlist(this);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("audit");

        modelBuilder.Entity<TestAuditLog>(b =>
        {
            b.ToTable("audit_logs");
            b.HasKey(x => x.Id);
            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.TenantId).HasColumnName("tenant_id");
            b.Property(x => x.Action).HasColumnName("action");
            b.Property(x => x.CreatedAt).HasColumnName("created_at");
        });
    }
}
