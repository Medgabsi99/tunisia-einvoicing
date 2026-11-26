namespace TunisiaEInvoicing.Modules.Audit.Contracts;

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

public sealed record AuditLogQuery(
    string? EntityType,
    string? EntityId,
    DateTimeOffset? From,
    DateTimeOffset? To,
    int Page = 1,
    int PageSize = 20);

public sealed record AuditLogPage(
    IReadOnlyList<AuditEntry> Items,
    int Page,
    int PageSize,
    int Total);

/// <summary>
/// Public contract for reading tenant-scoped append-only audit log entries (ADR 0001 / ADR 0006).
/// </summary>
public interface IAuditLogQueryService
{
    Task<AuditLogPage> QueryAsync(AuditLogQuery query, CancellationToken cancellationToken = default);
}
