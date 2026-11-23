namespace TunisiaEInvoicing.Infrastructure.Shared;

/// <summary>
/// Default system clock providing the current UTC time.
/// </summary>
public sealed class SystemClock : ISystemClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
