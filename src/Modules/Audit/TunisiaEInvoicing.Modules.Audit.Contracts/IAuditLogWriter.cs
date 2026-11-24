namespace TunisiaEInvoicing.Modules.Audit.Contracts;

/// <summary>
/// Append-only audit log entry data model.
/// </summary>
public sealed record AuditEntry(
    Guid Id,
    Guid TenantId,
    string EntityType,
    string EntityId,
    string Action,
    string? Details,
    DateTimeOffset Timestamp);

/// <summary>
/// Public contract for appending immutable audit records across module boundaries (ADR 0001 / ADR 0003).
/// </summary>
public interface IAuditLogWriter
{
    Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default);
}
