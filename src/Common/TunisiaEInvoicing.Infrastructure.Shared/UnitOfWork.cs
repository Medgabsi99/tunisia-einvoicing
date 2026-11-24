namespace TunisiaEInvoicing.Infrastructure.Shared;

using System.Data;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

public sealed class UnitOfWork : IUnitOfWork
{
    private readonly NpgsqlConnection _connection;
    private readonly List<DbContext> _enlistedContexts = [];
    private DbTransaction? _dbTransaction;
    private IDbContextTransaction? _currentTransaction;
    private bool _disposed;

    public DbConnection Connection => _connection;
    public IDbContextTransaction? CurrentTransaction => _currentTransaction;

    public UnitOfWork(string connectionString)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);
        _connection = new NpgsqlConnection(connectionString);
    }

    public async Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
    {
        if (_currentTransaction is not null)
        {
            return _currentTransaction;
        }

        if (_connection.State != ConnectionState.Open)
        {
            await _connection.OpenAsync(cancellationToken);
        }

        _dbTransaction = await _connection.BeginTransactionAsync(cancellationToken);

        foreach (var context in _enlistedContexts)
        {
            if (context.Database.CurrentTransaction is null)
            {
                context.Database.UseTransaction(_dbTransaction);
            }
        }

        _currentTransaction = new DbContextTransactionWrapper(_dbTransaction, this);
        return _currentTransaction;
    }

    public void Enlist(DbContext dbContext)
    {
        ArgumentNullException.ThrowIfNull(dbContext);
        if (!_enlistedContexts.Contains(dbContext))
        {
            _enlistedContexts.Add(dbContext);
            if (_dbTransaction is not null && dbContext.Database.CurrentTransaction is null)
            {
                dbContext.Database.UseTransaction(_dbTransaction);
            }
        }
    }

    public async Task CommitAsync(CancellationToken cancellationToken = default)
    {
        if (_dbTransaction is null)
        {
            throw new InvalidOperationException("No active transaction to commit.");
        }

        await _dbTransaction.CommitAsync(cancellationToken);
        await CleanupTransactionAsync();
    }

    public async Task RollbackAsync(CancellationToken cancellationToken = default)
    {
        if (_dbTransaction is not null)
        {
            await _dbTransaction.RollbackAsync(cancellationToken);
            await CleanupTransactionAsync();
        }
    }

    private async Task CleanupTransactionAsync()
    {
        if (_dbTransaction is not null)
        {
            await _dbTransaction.DisposeAsync();
            _dbTransaction = null;
            _currentTransaction = null;

            foreach (var context in _enlistedContexts)
            {
                try
                {
                    context.Database.UseTransaction(null);
                }
                catch (ObjectDisposedException)
                {
                    // Context was already disposed by caller
                }
            }
        }

        _enlistedContexts.Clear();
    }

    public async ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            await CleanupTransactionAsync();
            await _connection.DisposeAsync();
            _disposed = true;
        }
    }

    public void Dispose()
    {
        if (!_disposed)
        {
            if (_dbTransaction is not null)
            {
                try
                {
                    _dbTransaction.Dispose();
                }
                catch
                {
                    // Ignore exceptions during synchronous cleanup
                }
                _dbTransaction = null;
                _currentTransaction = null;
            }

            _connection.Dispose();
            _disposed = true;
        }
    }

    private sealed class DbContextTransactionWrapper : IDbContextTransaction
    {
        private readonly DbTransaction _transaction;
        private readonly UnitOfWork _owner;

        public DbContextTransactionWrapper(DbTransaction transaction, UnitOfWork owner)
        {
            _transaction = transaction;
            _owner = owner;
            TransactionId = Guid.NewGuid();
        }

        public Guid TransactionId { get; }

        public void Commit() => _owner.CommitAsync().GetAwaiter().GetResult();
        public Task CommitAsync(CancellationToken cancellationToken = default) => _owner.CommitAsync(cancellationToken);
        public void Rollback() => _owner.RollbackAsync().GetAwaiter().GetResult();
        public Task RollbackAsync(CancellationToken cancellationToken = default) => _owner.RollbackAsync(cancellationToken);
        public void Dispose() => _owner.RollbackAsync().GetAwaiter().GetResult();
        public ValueTask DisposeAsync() => new(_owner.RollbackAsync());
    }
}
