namespace TunisiaEInvoicing.Modules.Invoicing.Persistence;

using System;

internal sealed class IdempotencyCleanupOptions
{
    public const string SectionName = "Invoicing:Idempotency:Cleanup";

    public bool Enabled { get; set; } = true;

    public TimeSpan Interval { get; set; } = TimeSpan.FromHours(1);

    public int BatchSize { get; set; } = 1000;

    public TimeSpan InitialDelay { get; set; } = TimeSpan.FromMinutes(1);
}
