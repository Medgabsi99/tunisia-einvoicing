namespace TunisiaEInvoicing.Modules.Invoicing.Contracts;

using System;
using System.Threading;
using System.Threading.Tasks;

public sealed record TenantProfileContractDto(
    Guid TenantId,
    string LegalName,
    string MatriculeFiscal,
    string Address,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    uint ConcurrencyToken);

public sealed record UpsertTenantProfileCommand(
    string LegalName,
    string MatriculeFiscal,
    string Address,
    uint? ExpectedVersion);

public sealed record UpsertTenantProfileResult(
    TenantProfileContractDto Profile,
    bool Created);

/// <summary>
/// Application service contract for the per-tenant supplier profile (ADR 0006 Part B).
/// </summary>
public interface ITenantProfileService
{
    Task<TenantProfileContractDto?> GetCurrentAsync(CancellationToken cancellationToken = default);

    Task<UpsertTenantProfileResult> UpsertCurrentAsync(
        UpsertTenantProfileCommand command,
        CancellationToken cancellationToken = default);
}
