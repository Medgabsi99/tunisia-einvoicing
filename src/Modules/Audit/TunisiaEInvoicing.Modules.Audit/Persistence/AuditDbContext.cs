namespace TunisiaEInvoicing.Modules.Audit.Persistence;

using Microsoft.EntityFrameworkCore;
using TunisiaEInvoicing.Infrastructure.Shared;

internal sealed class AuditDbContext : DbContext
{
    private readonly ITenantContext? _tenantContext;

    public Guid? CurrentTenantId => _tenantContext?.CurrentTenantId.Value;

    public DbSet<AuditLogEntry> AuditLogs => Set<AuditLogEntry>();
    public DbSet<AuditChainHeadEntry> AuditChainHeads => Set<AuditChainHeadEntry>();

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
            b.ToTable("audit_logs", t =>
            {
                t.HasCheckConstraint("CK_audit_logs_sequence_number", "sequence_number >= 1");
                t.HasCheckConstraint("CK_audit_logs_previous_hash_hex", "previous_hash ~ '^[0-9a-f]{64}$'");
                t.HasCheckConstraint("CK_audit_logs_entry_hash_hex", "entry_hash ~ '^[0-9a-f]{64}$'");
            });
            b.HasKey(x => x.Id);

            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.TenantId).HasColumnName("tenant_id").IsRequired();
            b.Property(x => x.SequenceNumber)
                .HasColumnName("sequence_number")
                .ValueGeneratedOnAddOrUpdate()
                .IsRequired();
            b.Property(x => x.EntityType).HasColumnName("entity_type").HasMaxLength(100).IsRequired();
            b.Property(x => x.EntityId).HasColumnName("entity_id").HasMaxLength(100).IsRequired();
            b.Property(x => x.Action).HasColumnName("action").HasMaxLength(100).IsRequired();
            b.Property(x => x.Details).HasColumnName("details");
            b.Property(x => x.CreatedAt).HasColumnName("created_at").HasColumnType("timestamptz").IsRequired();
            b.Property(x => x.PreviousHash)
                .HasColumnName("previous_hash")
                .HasColumnType("character(64)")
                .ValueGeneratedOnAddOrUpdate()
                .IsRequired();
            b.Property(x => x.EntryHash)
                .HasColumnName("entry_hash")
                .HasColumnType("character(64)")
                .ValueGeneratedOnAddOrUpdate()
                .IsRequired();

            b.HasIndex(x => new { x.TenantId, x.CreatedAt })
                .HasDatabaseName("IX_audit_logs_tenant_id_created_at");

            b.HasIndex(x => new { x.TenantId, x.SequenceNumber })
                .IsUnique()
                .HasDatabaseName("IX_audit_logs_tenant_id_sequence_number");

            b.HasQueryFilter(e => CurrentTenantId == null || e.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<AuditChainHeadEntry>(b =>
        {
            b.ToTable("audit_chain_heads", t =>
            {
                t.HasCheckConstraint("CK_audit_chain_heads_last_seq", "last_sequence_number >= 0");
                t.HasCheckConstraint("CK_audit_chain_heads_last_hash_hex", "last_entry_hash ~ '^[0-9a-f]{64}$'");
            });
            b.HasKey(x => x.TenantId);

            b.Property(x => x.TenantId)
                .HasColumnName("tenant_id")
                .ValueGeneratedNever();
            b.Property(x => x.LastSequenceNumber)
                .HasColumnName("last_sequence_number")
                .IsRequired();
            b.Property(x => x.LastEntryHash)
                .HasColumnName("last_entry_hash")
                .HasColumnType("character(64)")
                .IsRequired();

            b.HasQueryFilter(e => CurrentTenantId == null || e.TenantId == CurrentTenantId);
        });
    }
}
