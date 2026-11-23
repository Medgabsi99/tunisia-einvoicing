namespace TunisiaEInvoicing.Infrastructure.Shared;

/// <summary>
/// Abstraction for atomic transactional coordination across module boundaries
/// as defined in ADR 0001 (shared unit of work for the Issue transaction).
/// </summary>
public interface IUnitOfWork
{
    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}
