namespace TunisiaEInvoicing.Modules.Identity.Services;

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Persistence;

internal sealed class TenantUserVerificationService : ITenantUserVerificationService
{
    private readonly IdentityDbContext _dbContext;
    private readonly ITenantContext _tenantContext;

    public TenantUserVerificationService(
        IdentityDbContext dbContext,
        ITenantContext tenantContext)
    {
        _dbContext = dbContext;
        _tenantContext = tenantContext;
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
        _ = _tenantContext.CurrentTenantId;

        var user = await _dbContext.Users
            .FirstOrDefaultAsync(u => u.Id == userId, cancellationToken);

        if (user is null)
        {
            return false;
        }

        user.Deactivate();
        await _dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }
}
