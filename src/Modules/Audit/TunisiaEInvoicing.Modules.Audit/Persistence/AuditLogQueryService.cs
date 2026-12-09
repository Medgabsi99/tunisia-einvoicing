namespace TunisiaEInvoicing.Modules.Audit.Persistence;

using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Contracts;

internal sealed class AuditLogQueryService : IAuditLogQueryService
{
    private readonly AuditDbContext _dbContext;
    private readonly ITenantContext _tenantContext;

    public AuditLogQueryService(AuditDbContext dbContext, ITenantContext tenantContext)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
    }

    public async Task<AuditLogPage> QueryAsync(AuditLogQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);

        // Force fail-closed tenant resolution before executing any EF query.
        _ = _tenantContext.CurrentTenantId;

        var filtered = _dbContext.AuditLogs.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(query.EntityType))
        {
            var entityType = query.EntityType.Trim();
            filtered = filtered.Where(x => x.EntityType == entityType);
        }

        if (!string.IsNullOrWhiteSpace(query.EntityId))
        {
            var entityId = query.EntityId.Trim();
            filtered = filtered.Where(x => x.EntityId == entityId);
        }

        if (query.From.HasValue)
        {
            filtered = filtered.Where(x => x.CreatedAt >= query.From.Value);
        }

        if (query.To.HasValue)
        {
            filtered = filtered.Where(x => x.CreatedAt <= query.To.Value);
        }

        var total = await filtered.CountAsync(cancellationToken);

        var items = await filtered
            .OrderByDescending(x => x.CreatedAt)
            .ThenByDescending(x => x.SequenceNumber)
            .ThenByDescending(x => x.Id)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(x => new AuditEntry(
                x.Id,
                x.TenantId,
                x.EntityType,
                x.EntityId,
                x.Action,
                x.Details,
                x.CreatedAt))
            .ToListAsync(cancellationToken);

        return new AuditLogPage(items, query.Page, query.PageSize, total);
    }
}
