namespace TunisiaEInvoicing.Modules.Invoicing.Persistence.Configurations;

using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TunisiaEInvoicing.Infrastructure.Shared;

internal sealed class IdempotencyKeyConfiguration : IEntityTypeConfiguration<IdempotencyKeyEntity>
{
    public void Configure(EntityTypeBuilder<IdempotencyKeyEntity> builder)
    {
        builder.ToTable("idempotency_keys");

        builder.HasKey(x => new { x.TenantId, x.Key });

        builder.Property(x => x.TenantId)
            .HasConversion(id => id.Value, val => new TenantId(val))
            .HasColumnName("tenant_id")
            .IsRequired();

        builder.Property(x => x.Key)
            .HasColumnName("key")
            .HasMaxLength(64)
            .IsRequired();

        builder.Property(x => x.Method)
            .HasColumnName("method")
            .HasMaxLength(16)
            .IsRequired();

        builder.Property(x => x.RouteTemplate)
            .HasColumnName("route_template")
            .HasMaxLength(200)
            .IsRequired();

        builder.Property(x => x.RequestHash)
            .HasColumnName("request_hash")
            .HasColumnType("character(64)")
            .HasMaxLength(64)
            .IsRequired();

        builder.Property(x => x.ResponseStatus)
            .HasColumnName("response_status")
            .IsRequired();

        builder.Property(x => x.ResourceId)
            .HasColumnName("resource_id")
            .IsRequired();

        builder.Property(x => x.CreatedAt)
            .HasColumnName("created_at")
            .HasColumnType("timestamptz")
            .IsRequired();

        builder.Property(x => x.ExpiresAt)
            .HasColumnName("expires_at")
            .HasColumnType("timestamptz")
            .IsRequired();

        builder.HasIndex(x => x.ExpiresAt)
            .HasDatabaseName("IX_idempotency_keys_expires_at");
    }
}
