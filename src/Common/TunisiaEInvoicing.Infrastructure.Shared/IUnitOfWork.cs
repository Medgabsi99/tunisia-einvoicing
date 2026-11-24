namespace TunisiaEInvoicing.Infrastructure.Shared;

using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

public interface IUnitOfWork : IAsyncDisposable, IDisposable
{
    DbConnection Connection { get; }
    IDbContextTransaction? CurrentTransaction { get; }
    Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default);
    void Enlist(DbContext dbContext);
    Task CommitAsync(CancellationToken cancellationToken = default);
    Task RollbackAsync(CancellationToken cancellationToken = default);
}
