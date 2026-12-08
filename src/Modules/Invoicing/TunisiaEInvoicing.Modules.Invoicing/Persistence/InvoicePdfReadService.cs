namespace TunisiaEInvoicing.Modules.Invoicing.Persistence;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;

internal sealed class InvoicePdfReadService(
    InvoicingDbContext dbContext,
    ITenantContext tenantContext,
    ILogger<InvoicePdfReadService> logger) : IInvoicePdfReadService
{
    private static readonly Action<ILogger, Guid, Guid, Exception?> LogIntegrityFailure =
        LoggerMessage.Define<Guid, Guid>(
            LogLevel.Error,
            new EventId(7901, nameof(InvoicePdfReadService)),
            "PDF projection integrity check failed for invoice {InvoiceId} in tenant {TenantId}.");

    public async Task<InvoicePdfProjectionDto?> GetPdfProjectionAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        // Enforce active tenant context resolution before executing the tenant-filtered query.
        var tenantId = tenantContext.CurrentTenantId.Value;

        // Load with the exact Include(i => i.Lines) ordering used by IssueInvoiceService, ContentHashCalculator,
        // and SignInvoiceService so lines match Totals.LineResults deterministically by positional index.
        var invoice = await dbContext.Invoices
            .AsNoTracking()
            .Include(i => i.Lines)
            .FirstOrDefaultAsync(i => i.Id == new InvoiceId(invoiceId), cancellationToken);

        if (invoice is null)
        {
            return null;
        }

        if (invoice.Status == InvoiceStatus.Draft)
        {
            throw new InvoiceDraftPdfNotAllowedException();
        }

        if (invoice.Number is null ||
            string.IsNullOrWhiteSpace(invoice.Number.Value) ||
            invoice.Totals is null ||
            invoice.Lines.Count == 0 ||
            invoice.Totals.LineResults.Count != invoice.Lines.Count ||
            !invoice.VerifyContentHash())
        {
            LogIntegrityFailure(logger, invoiceId, tenantId, null);
            throw new InvoiceIntegrityException();
        }

        string? documentSha256 = null;
        if (!string.IsNullOrWhiteSpace(invoice.TtnDocumentSha256))
        {
            documentSha256 = invoice.TtnDocumentSha256;
        }
        else if (invoice.SignedDocumentBytes is { Length: > 0 })
        {
            documentSha256 = Convert.ToHexStringLower(SHA256.HashData(invoice.SignedDocumentBytes));
        }

        var lines = new List<InvoiceLineContractDto>(invoice.Lines.Count);
        for (var i = 0; i < invoice.Lines.Count; i++)
        {
            var line = invoice.Lines[i];
            var lineTax = invoice.Totals.LineResults[i];
            lines.Add(new InvoiceLineContractDto(
                line.Id,
                line.Description,
                line.Quantity,
                line.UnitPriceExclTax,
                line.VatRate,
                lineTax.NetAmount,
                lineTax.VatAmount));
        }

        var totals = new InvoiceTotalsContractDto(
            invoice.Totals.VatSummaries
                .Select(v => new InvoiceVatSummaryContractDto(v.VatRate, v.TaxableAmount, v.VatAmount))
                .ToList(),
            invoice.Totals.TotalExclTax,
            invoice.Totals.TotalVat,
            invoice.Totals.FiscalStamp,
            invoice.Totals.TotalPayable);

        return new InvoicePdfProjectionDto(
            invoice.Id.Value,
            invoice.Kind.ToString(),
            invoice.Status.ToString(),
            invoice.Number.Value,
            invoice.OriginalInvoiceNumber?.Value,
            invoice.IssueDate,
            invoice.IssuedAt,
            invoice.SignedAt,
            invoice.SubmittedAt,
            invoice.TtnRegisteredAt ?? invoice.RegisteredAt,
            invoice.TtnRegistrationReference,
            invoice.RejectedAt,
            invoice.TtnRejectionCode,
            invoice.SupplierMatriculeFiscal,
            invoice.SupplierLegalName,
            invoice.SupplierAddress,
            new InvoiceCustomerContractDto(
                invoice.Customer.Name,
                invoice.Customer.Address,
                invoice.Customer.MatriculeFiscal),
            lines,
            totals,
            documentSha256);
    }
}
