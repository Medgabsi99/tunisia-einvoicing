namespace TunisiaEInvoicing.Modules.Audit.Persistence;

using TunisiaEInvoicing.Modules.Audit.Contracts;

internal sealed class AuditLogWriter : IAuditLogWriter
{
    private readonly AuditDbContext _dbContext;

    public AuditLogWriter(AuditDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var log = new AuditLogEntry
        {
            Id = entry.Id == Guid.Empty ? Guid.NewGuid() : entry.Id,
            TenantId = entry.TenantId,
            EntityType = entry.EntityType,
            EntityId = entry.EntityId,
            Action = entry.Action,
            Details = entry.Details,
            CreatedAt = AuditHashCalculator.TruncateToMicroseconds(entry.Timestamp)
        };

        _dbContext.AuditLogs.Add(log);
        await _dbContext.SaveChangesAsync(cancellationToken);
    }
}
