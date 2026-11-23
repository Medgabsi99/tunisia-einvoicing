namespace TunisiaEInvoicing.Infrastructure.Shared;

/// <summary>
/// Abstraction for clock time to allow deterministic testing and isolation from system clock drift.
/// </summary>
public interface ISystemClock
{
    DateTimeOffset UtcNow { get; }
}
