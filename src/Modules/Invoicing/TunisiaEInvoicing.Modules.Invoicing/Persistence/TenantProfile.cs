namespace TunisiaEInvoicing.Modules.Invoicing.Persistence;

using System;
using TunisiaEInvoicing.Infrastructure.Shared;

/// <summary>
/// Persisted supplier profile for a single tenant (one legal entity per tenant [ASSUMPTION A08]).
/// Matricule fiscal becomes immutable once the tenant has at least one non-draft (issued+) document.
/// </summary>
internal sealed class TenantProfile
{
    public TenantId TenantId { get; private set; }
    public string LegalName { get; private set; }
    public string MatriculeFiscal { get; private set; }
    public string Address { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

#pragma warning disable CS8618
    private TenantProfile() { }
#pragma warning restore CS8618

    public TenantProfile(
        TenantId tenantId,
        string legalName,
        string matriculeFiscal,
        string address,
        DateTimeOffset createdAt)
    {
        TenantId = tenantId;
        LegalName = legalName;
        MatriculeFiscal = matriculeFiscal;
        Address = address;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public void Update(
        string legalName,
        string matriculeFiscal,
        string address,
        DateTimeOffset updatedAt)
    {
        LegalName = legalName;
        MatriculeFiscal = matriculeFiscal;
        Address = address;
        UpdatedAt = updatedAt;
    }
}
