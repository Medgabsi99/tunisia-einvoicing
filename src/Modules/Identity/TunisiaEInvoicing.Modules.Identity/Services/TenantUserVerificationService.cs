namespace TunisiaEInvoicing.Modules.Identity.Services;

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Persistence;

internal sealed class TenantUserVerificationService : ITenantUserVerificationService
{
    private readonly IdentityDbContext _dbContext;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IAuditLogWriter _auditLogWriter;
    private readonly ISystemClock _clock;
    private readonly ITenantContext _tenantContext;

    public TenantUserVerificationService(
        IdentityDbContext dbContext,
        IUnitOfWork unitOfWork,
        IAuditLogWriter auditLogWriter,
        ISystemClock clock,
        ITenantContext tenantContext)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
        _auditLogWriter = auditLogWriter ?? throw new ArgumentNullException(nameof(auditLogWriter));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
    }

    public async Task<UserDto?> GetUserInCurrentTenantAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        // Force explicit evaluation of ITenantContext so fail-closed checks execute before query execution.
        _ = _tenantContext.CurrentTenantId;

        var user = await _dbContext.Users
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);

        return user?.ToDto();
    }

    public async Task<bool> DeactivateUserInCurrentTenantAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var tenantId = _tenantContext.CurrentTenantId;

        await _unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            var user = await _dbContext.Users
                .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);

            if (user is null)
            {
                await _unitOfWork.RollbackAsync(CancellationToken.None);
                return false;
            }

            if (user.IsActive)
            {
                var now = _clock.UtcNow;
                user.Deactivate();
                await _dbContext.SaveChangesAsync(cancellationToken);

                await _auditLogWriter.WriteAsync(new AuditEntry(
                    Id: Guid.NewGuid(),
                    TenantId: tenantId.Value,
                    EntityType: "User",
                    EntityId: user.Id.ToString(),
                    Action: "UserDeactivated",
                    Details: $"User '{user.Id}' deactivated",
                    Timestamp: now), cancellationToken);

                await _unitOfWork.CommitAsync(cancellationToken);
            }
            else
            {
                await _unitOfWork.RollbackAsync(CancellationToken.None);
            }

            return true;
        }
        catch
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            throw;
        }
    }
}
