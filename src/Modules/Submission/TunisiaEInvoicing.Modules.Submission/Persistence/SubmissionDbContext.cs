namespace TunisiaEInvoicing.Modules.Submission.Persistence;

using System;
using Microsoft.EntityFrameworkCore;
using TunisiaEInvoicing.Infrastructure.Shared;

internal sealed class SubmissionDbContext : DbContext
{
    private readonly ITenantContext _tenantContext;

    public Guid CurrentTenantId => _tenantContext.CurrentTenantId.Value;

    public DbSet<SubmissionRecord> Submissions => Set<SubmissionRecord>();

    public SubmissionDbContext(
        DbContextOptions<SubmissionDbContext> options,
        ITenantContext tenantContext,
        IUnitOfWork? unitOfWork = null)
        : base(options)
    {
        _tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
        unitOfWork?.Enlist(this);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasDefaultSchema("submission");

        modelBuilder.Entity<SubmissionRecord>(b =>
        {
            b.ToTable("submissions", t =>
            {
                t.HasCheckConstraint("CK_submissions_state", "state IN (1, 2, 3, 4, 5)");
                t.HasCheckConstraint("CK_submissions_attempt_count", "attempt_count >= 0");
                t.HasCheckConstraint("CK_submissions_resubmit_count", "resubmit_count >= 0");
                t.HasCheckConstraint("CK_submissions_inflight_lease", "state <> 2 OR (lease_expires_at IS NOT NULL AND claim_token IS NOT NULL)");
            });

            b.HasKey(x => x.Id);

            b.Property(x => x.Id).HasColumnName("id");
            b.Property(x => x.TenantId).HasColumnName("tenant_id").IsRequired();
            b.Property(x => x.InvoiceId).HasColumnName("invoice_id").IsRequired();

            b.Property(x => x.State)
                .HasColumnName("state")
                .HasColumnType("smallint")
                .IsRequired();

            b.Property(x => x.AttemptCount)
                .HasColumnName("attempt_count")
                .IsRequired();

            b.Property(x => x.NextAttemptAt)
                .HasColumnName("next_attempt_at")
                .HasColumnType("timestamptz")
                .IsRequired();

            b.Property(x => x.LeaseExpiresAt)
                .HasColumnName("lease_expires_at")
                .HasColumnType("timestamptz");

            b.Property(x => x.ClaimToken)
                .HasColumnName("claim_token")
                .HasColumnType("uuid");

            b.Property(x => x.LastErrorCode)
                .HasColumnName("last_error_code")
                .HasMaxLength(128);

            b.Property(x => x.ResubmitCount)
                .HasColumnName("resubmit_count")
                .HasDefaultValue(0)
                .IsRequired();

            b.Property(x => x.LastResubmittedAt)
                .HasColumnName("last_resubmitted_at")
                .HasColumnType("timestamptz");

            b.Property(x => x.LastResubmittedByUserId)
                .HasColumnName("last_resubmitted_by_user_id")
                .HasColumnType("uuid");

            b.Property(x => x.CreatedAt)
                .HasColumnName("created_at")
                .HasColumnType("timestamptz")
                .IsRequired();

            b.Property(x => x.UpdatedAt)
                .HasColumnName("updated_at")
                .HasColumnType("timestamptz")
                .IsRequired();

            b.Property<uint>("xmin")
                .HasColumnName("xmin")
                .HasColumnType("xid")
                .IsRowVersion();

            b.HasIndex(x => new { x.TenantId, x.InvoiceId })
                .IsUnique()
                .HasDatabaseName("IX_submissions_tenant_id_invoice_id");

            b.HasIndex(x => new { x.State, x.NextAttemptAt, x.LeaseExpiresAt })
                .HasDatabaseName("IX_submissions_state_schedule");

            b.HasQueryFilter(e => e.TenantId == CurrentTenantId);
        });
    }
}
