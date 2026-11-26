namespace TunisiaEInvoicing.Modules.Identity.Contracts;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Minimal tenant-scoped identity verification operations (Phase 4 Part B).
/// Executes strictly within the active ITenantContext via EF Core global query filters
/// without exposing invoice business endpoints.
/// </summary>
public interface ITenantUserVerificationService
{
    Task<UserDto?> GetUserInCurrentTenantAsync(Guid userId, CancellationToken cancellationToken = default);
    Task<bool> DeactivateUserInCurrentTenantAsync(Guid userId, CancellationToken cancellationToken = default);
}
