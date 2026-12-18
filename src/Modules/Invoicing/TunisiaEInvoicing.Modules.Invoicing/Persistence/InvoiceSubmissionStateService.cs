namespace TunisiaEInvoicing.Modules.Invoicing.Persistence;

using System;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;

/// <summary>
/// Implements cross-module submission state transitions on <c>invoicing.invoices</c>.
/// Participates in the caller's active <see cref="IUnitOfWork"/> transaction so cross-module updates
/// commit or roll back atomically without bypassing EF Core tenant query filters.
/// </summary>
internal sealed class InvoiceSubmissionStateService : IInvoiceSubmissionStateService
{
    private readonly InvoicingDbContext _dbContext;
    private readonly ITenantContext _tenantContext;

    public InvoiceSubmissionStateService(
        InvoicingDbContext dbContext,
        ITenantContext tenantContext)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
    }

    public async Task<SignedInvoiceSubmissionDocumentDto?> GetSignedDocumentForSubmissionAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        if (invoiceId == Guid.Empty)
        {
            return null;
        }

        // Tenant-filtered via InvoicingDbContext global query filter; never uses IgnoreQueryFilters().
        var row = await _dbContext.Invoices
            .AsNoTracking()
            .Where(i => i.Id == new InvoiceId(invoiceId))
            .Select(i => new
            {
                Id = i.Id.Value,
                i.Status,
                Number = i.Number != null ? i.Number.Value : null,
                i.SignedDocumentBytes,
                i.SignedAt,
                i.SignerCertificateThumbprint,
                i.SignerKind
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            return null;
        }

        return new SignedInvoiceSubmissionDocumentDto(
            InvoiceId: row.Id,
            Status: row.Status.ToString(),
            InvoiceNumber: row.Number,
            SignedDocumentBytes: row.SignedDocumentBytes ?? [],
            SignedAt: row.SignedAt,
            SignerCertificateThumbprint: row.SignerCertificateThumbprint,
            SignerKind: row.SignerKind);
    }

    public async Task<string?> GetInvoiceStatusAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        if (invoiceId == Guid.Empty)
        {
            return null;
        }

        _ = _tenantContext.CurrentTenantId;

        // Tenant-filtered via InvoicingDbContext global query filter; never uses IgnoreQueryFilters().
        var status = await _dbContext.Invoices
            .AsNoTracking()
            .Where(i => i.Id == new InvoiceId(invoiceId))
            .Select(i => (InvoiceStatus?)i.Status)
            .FirstOrDefaultAsync(cancellationToken);

        return status?.ToString();
    }

    public async Task MarkSubmittedAsync(
        Guid invoiceId,
        DateTimeOffset submittedAt,
        CancellationToken cancellationToken = default)
    {
        if (invoiceId == Guid.Empty)
        {
            throw new InvoiceNotFoundException();
        }

        var lockedStatus = await LockTenantInvoiceRowAsync(invoiceId, cancellationToken);
        if (lockedStatus is null)
        {
            throw new InvoiceNotFoundException();
        }

        switch (lockedStatus.Value)
        {
            case InvoiceStatus.Draft:
            case InvoiceStatus.Issued:
                throw new InvoiceNotSignedException(lockedStatus.Value.ToString());
            case InvoiceStatus.Submitted:
            case InvoiceStatus.Registered:
            case InvoiceStatus.Rejected:
                throw new InvoiceAlreadySubmittedException(lockedStatus.Value.ToString());
            case InvoiceStatus.Signed:
                break;
            default:
                throw new InvalidOperationException($"Unsupported invoice status '{lockedStatus.Value}'.");
        }

        var invoice = await _dbContext.Invoices
            .FirstOrDefaultAsync(i => i.Id == new InvoiceId(invoiceId), cancellationToken);

        if (invoice is null)
        {
            throw new InvoiceNotFoundException();
        }

        if (invoice.Status != InvoiceStatus.Signed)
        {
            throw new InvoiceNotSignedException(invoice.Status.ToString());
        }

        if (string.IsNullOrWhiteSpace(invoice.SignerCertificateThumbprint) ||
            string.IsNullOrWhiteSpace(invoice.SignerKind) ||
            invoice.SignedDocumentBytes is null ||
            invoice.SignedDocumentBytes.Length == 0)
        {
            throw new InvoiceSignerIdentityMissingException();
        }

        invoice.MarkSubmitted(submittedAt);
        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkRegisteredAsync(
        RegisterInvoiceReceiptCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.InvoiceId == Guid.Empty)
        {
            throw new InvoiceNotFoundException();
        }

        var lockedStatus = await LockTenantInvoiceRowAsync(command.InvoiceId, cancellationToken);
        if (lockedStatus is null)
        {
            throw new InvoiceNotFoundException();
        }

        if (lockedStatus.Value != InvoiceStatus.Submitted)
        {
            throw new InvoiceNotSubmittedException(lockedStatus.Value.ToString());
        }

        var invoice = await _dbContext.Invoices
            .FirstOrDefaultAsync(i => i.Id == new InvoiceId(command.InvoiceId), cancellationToken);

        if (invoice is null)
        {
            throw new InvoiceNotFoundException();
        }

        invoice.RegisterWithMockReceipt(
            command.RegistrationReference,
            command.DocumentSha256,
            command.RegisteredAt,
            command.Receipt,
            command.GatewayKeyId);

        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task MarkRejectedAsync(
        RejectInvoiceSubmissionCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (command.InvoiceId == Guid.Empty)
        {
            throw new InvoiceNotFoundException();
        }

        var lockedStatus = await LockTenantInvoiceRowAsync(command.InvoiceId, cancellationToken);
        if (lockedStatus is null)
        {
            throw new InvoiceNotFoundException();
        }

        if (lockedStatus.Value != InvoiceStatus.Submitted)
        {
            throw new InvoiceNotSubmittedException(lockedStatus.Value.ToString());
        }

        var invoice = await _dbContext.Invoices
            .FirstOrDefaultAsync(i => i.Id == new InvoiceId(command.InvoiceId), cancellationToken);

        if (invoice is null)
        {
            throw new InvoiceNotFoundException();
        }

        invoice.RejectWithCode(command.RejectionCode, command.RejectedAt);
        await _dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<InvoiceSubmissionProjectionDto?> GetSubmissionProjectionAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        if (invoiceId == Guid.Empty)
        {
            return null;
        }

        _ = _tenantContext.CurrentTenantId;

        // Tenant-filtered via InvoicingDbContext global query filter; never uses IgnoreQueryFilters().
        return await _dbContext.Invoices
            .AsNoTracking()
            .Where(i => i.Id == new InvoiceId(invoiceId))
            .Select(i => new InvoiceSubmissionProjectionDto(
                i.TtnRegistrationReference,
                i.TtnRegisteredAt ?? i.RegisteredAt,
                i.TtnRejectionCode))
            .FirstOrDefaultAsync(cancellationToken);
    }

    public async Task<InvoiceRegistrationReceiptDto?> GetRegistrationReceiptAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        if (invoiceId == Guid.Empty)
        {
            return null;
        }

        _ = _tenantContext.CurrentTenantId;

        // Tenant-filtered via InvoicingDbContext global query filter; never uses IgnoreQueryFilters().
        var row = await _dbContext.Invoices
            .AsNoTracking()
            .Where(i => i.Id == new InvoiceId(invoiceId))
            .Select(i => new
            {
                i.Status,
                i.TtnRegistrationReference,
                RegisteredAt = i.TtnRegisteredAt ?? i.RegisteredAt,
                i.TtnDocumentSha256,
                i.TtnGatewayKeyId,
                i.TtnReceipt
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            return null;
        }

        if (row.Status != InvoiceStatus.Registered ||
            string.IsNullOrWhiteSpace(row.TtnRegistrationReference) ||
            row.RegisteredAt is null ||
            string.IsNullOrWhiteSpace(row.TtnDocumentSha256) ||
            string.IsNullOrWhiteSpace(row.TtnGatewayKeyId) ||
            string.IsNullOrWhiteSpace(row.TtnReceipt))
        {
            throw new InvoiceNotRegisteredException(row.Status.ToString());
        }

        return new InvoiceRegistrationReceiptDto(
            row.TtnRegistrationReference,
            row.RegisteredAt.Value,
            row.TtnDocumentSha256,
            row.TtnGatewayKeyId,
            row.TtnReceipt);
    }

    private async Task<InvoiceStatus?> LockTenantInvoiceRowAsync(
        Guid invoiceId,
        CancellationToken cancellationToken)
    {
        var currentTx = _dbContext.Database.CurrentTransaction
            ?? throw new InvalidOperationException("Cross-module invoice state transition requires an active transaction.");

        var tenantId = _tenantContext.CurrentTenantId;
        var conn = _dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(cancellationToken);
        }

        await using var lockCmd = conn.CreateCommand();
        lockCmd.Transaction = currentTx.GetDbTransaction();
        lockCmd.CommandText = @"
SELECT status
FROM invoicing.invoices
WHERE id = @invoiceId AND tenant_id = @tenantId
FOR UPDATE;";

        var pInvoice = lockCmd.CreateParameter();
        pInvoice.ParameterName = "@invoiceId";
        pInvoice.Value = invoiceId;
        lockCmd.Parameters.Add(pInvoice);

        var pTenant = lockCmd.CreateParameter();
        pTenant.ParameterName = "@tenantId";
        pTenant.Value = tenantId.Value;
        lockCmd.Parameters.Add(pTenant);

        var scalar = await lockCmd.ExecuteScalarAsync(cancellationToken);
        if (scalar is null or DBNull)
        {
            return null;
        }

        return (InvoiceStatus)Convert.ToInt16(scalar, CultureInfo.InvariantCulture);
    }
}
