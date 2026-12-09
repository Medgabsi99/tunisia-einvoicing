namespace TunisiaEInvoicing.Modules.Audit.Persistence;

internal sealed class AuditLogEntry
{
    public Guid Id { get; set; }
    public Guid TenantId { get; set; }
    public long SequenceNumber { get; set; }
    public string EntityType { get; set; } = string.Empty;
    public string EntityId { get; set; } = string.Empty;
    public string Action { get; set; } = string.Empty;
    public string? Details { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public string PreviousHash { get; set; } = string.Empty;
    public string EntryHash { get; set; } = string.Empty;
}
