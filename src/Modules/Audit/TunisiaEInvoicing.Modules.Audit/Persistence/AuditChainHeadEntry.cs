namespace TunisiaEInvoicing.Modules.Audit.Persistence;

using System;

internal sealed class AuditChainHeadEntry
{
    public Guid TenantId { get; set; }
    public long LastSequenceNumber { get; set; }
    public string LastEntryHash { get; set; } = string.Empty;
}
