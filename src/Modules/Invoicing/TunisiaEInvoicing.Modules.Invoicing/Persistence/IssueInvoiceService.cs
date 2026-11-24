namespace TunisiaEInvoicing.Modules.Invoicing.Persistence;

using System.Data;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Taxation.Contracts;

internal sealed class IssueInvoiceService : IIssueInvoiceService
{
    private readonly InvoicingDbContext _dbContext;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ITaxCalculator _taxCalculator;
    private readonly IMatriculeFiscalValidator _matriculeValidator;
    private readonly ISystemClock _clock;
    private readonly IAuditLogWriter _auditLogWriter;
    private readonly INumberSequenceAllocator _allocator;
    private readonly ITenantContext _tenantContext;

    public IssueInvoiceService(
        InvoicingDbContext dbContext,
        IUnitOfWork unitOfWork,
        ITaxCalculator taxCalculator,
        IMatriculeFiscalValidator matriculeValidator,
        ISystemClock clock,
        IAuditLogWriter auditLogWriter,
        INumberSequenceAllocator allocator,
        ITenantContext tenantContext)
    {
        _dbContext = dbContext;
        _unitOfWork = unitOfWork;
        _taxCalculator = taxCalculator;
        _matriculeValidator = matriculeValidator;
        _clock = clock;
        _auditLogWriter = auditLogWriter;
        _allocator = allocator;
        _tenantContext = tenantContext;
    }

    public async Task<IssueInvoiceResult> IssueInvoiceAsync(
        IssueInvoiceCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        if (_tenantContext.CurrentTenantId.Value != command.TenantId)
        {
            throw new InvalidOperationException(
                $"Cross-tenant access violation: Current tenant is '{_tenantContext.CurrentTenantId.Value}', command specifies '{command.TenantId}'.");
        }

        await _unitOfWork.BeginTransactionAsync(cancellationToken);

        try
        {
            // 1. Load draft invoice with tenant filter
            var invoice = await _dbContext.Invoices
                .Include(i => i.Lines)
                .FirstOrDefaultAsync(i => i.Id == new InvoiceId(command.InvoiceId), cancellationToken);

            if (invoice is null)
            {
                await _unitOfWork.RollbackAsync(cancellationToken);
                return new IssueInvoiceResult(false, null, "Invoice not found or does not belong to the current tenant.");
            }

            if (invoice.Status != InvoiceStatus.Draft)
            {
                await _unitOfWork.RollbackAsync(cancellationToken);
                return new IssueInvoiceResult(false, null, $"Invoice is not in Draft state (current: {invoice.Status}).");
            }

            // 2. If Credit Note, execute cumulative credit checks with row lock on original invoice
            if (invoice.Kind == DocumentKind.CreditNote)
            {
                if (invoice.OriginalInvoiceNumber is null)
                {
                    throw new CreditNoteValidationException("Credit note must reference an original invoice number.");
                }

                await ValidateCreditNoteCumulativeAmountAsync(invoice, cancellationToken);
            }

            // 3. Allocate gapless number under transaction lock
            var series = NumberingPolicy.GetSeriesCode(invoice.Kind);
            var fiscalYear = invoice.IssueDate.Year;
            var allocatedSeq = await _allocator.AllocateNextAsync(
                invoice.TenantId,
                series,
                fiscalYear,
                cancellationToken);

            var invoiceNumber = new InvoiceNumber(series, fiscalYear, allocatedSeq);

            // 4. Execute domain Issue invariant transition
            invoice.Issue(invoiceNumber, _clock.UtcNow, _taxCalculator, _matriculeValidator);
            await _dbContext.SaveChangesAsync(cancellationToken);

            // 5. Append-only audit record via Audit contract
            await _auditLogWriter.WriteAsync(new AuditEntry(
                Id: Guid.NewGuid(),
                TenantId: invoice.TenantId.Value,
                EntityType: "Invoice",
                EntityId: invoice.Id.Value.ToString(),
                Action: "Issued",
                Details: $"{invoice.Kind} {invoiceNumber.Value} issued with total {invoice.Totals!.TotalPayable:0.000} TND",
                Timestamp: _clock.UtcNow), cancellationToken);

            // 6. Outbox row in invoicing schema
            var outboxPayload = JsonSerializer.Serialize(new
            {
                InvoiceId = invoice.Id.Value,
                TenantId = invoice.TenantId.Value,
                InvoiceNumber = invoiceNumber.Value,
                Kind = invoice.Kind.ToString(),
                TotalPayable = invoice.Totals.TotalPayable,
                IssuedAt = invoice.IssuedAt
            });

            _dbContext.OutboxMessages.Add(new OutboxMessage
            {
                Id = Guid.NewGuid(),
                OccurredAt = _clock.UtcNow,
                Type = "InvoiceIssued",
                Payload = outboxPayload,
                ProcessedAt = null
            });
            await _dbContext.SaveChangesAsync(cancellationToken);

            // 7. Commit atomic transaction
            await _unitOfWork.CommitAsync(cancellationToken);

            return new IssueInvoiceResult(true, invoiceNumber.Value, null);
        }
        catch
        {
            await _unitOfWork.RollbackAsync(cancellationToken);
            throw;
        }
    }

    private async Task ValidateCreditNoteCumulativeAmountAsync(
        Invoice creditNote,
        CancellationToken cancellationToken)
    {
        var conn = _dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(cancellationToken);
        }

        var currentTx = _dbContext.Database.CurrentTransaction;

        // A. Lock original invoice row (SELECT ... FOR UPDATE)
        await using var lockCmd = conn.CreateCommand();
        if (currentTx is not null)
        {
            lockCmd.Transaction = currentTx.GetDbTransaction();
        }

        lockCmd.CommandText = @"
SELECT total_payable
FROM invoicing.invoices
WHERE tenant_id = @tenantId AND number = @originalNumber
FOR UPDATE;";

        var pTenant1 = lockCmd.CreateParameter();
        pTenant1.ParameterName = "@tenantId";
        pTenant1.Value = creditNote.TenantId.Value;
        lockCmd.Parameters.Add(pTenant1);

        var pOrigNum1 = lockCmd.CreateParameter();
        pOrigNum1.ParameterName = "@originalNumber";
        pOrigNum1.Value = creditNote.OriginalInvoiceNumber!.Value;
        lockCmd.Parameters.Add(pOrigNum1);

        var originalTotalObj = await lockCmd.ExecuteScalarAsync(cancellationToken);
        if (originalTotalObj is null or DBNull)
        {
            throw new CreditNoteValidationException(
                $"Original invoice '{creditNote.OriginalInvoiceNumber.Value}' was not found for tenant '{creditNote.TenantId.Value}'.");
        }

        var originalInvoiceTotal = Convert.ToDecimal(originalTotalObj, System.Globalization.CultureInfo.InvariantCulture);

        // B. Sum already-issued credit notes for this original invoice
        // [ASSUMPTION A15]: Total payable (incl. tax and stamp) is the basis; rejected credit notes (status=6) do not consume balance [OPEN question 5].
        await using var sumCmd = conn.CreateCommand();
        if (currentTx is not null)
        {
            sumCmd.Transaction = currentTx.GetDbTransaction();
        }

        sumCmd.CommandText = @"
SELECT COALESCE(SUM(total_payable), 0)
FROM invoicing.invoices
WHERE tenant_id = @tenantId
  AND original_invoice_number = @originalNumber
  AND kind = 2
  AND status IN (2, 3, 4, 5);";

        var pTenant2 = sumCmd.CreateParameter();
        pTenant2.ParameterName = "@tenantId";
        pTenant2.Value = creditNote.TenantId.Value;
        sumCmd.Parameters.Add(pTenant2);

        var pOrigNum2 = sumCmd.CreateParameter();
        pOrigNum2.ParameterName = "@originalNumber";
        pOrigNum2.Value = creditNote.OriginalInvoiceNumber.Value;
        sumCmd.Parameters.Add(pOrigNum2);

        var previouslyCreditedObj = await sumCmd.ExecuteScalarAsync(cancellationToken);
        var previouslyCreditedTotal = Convert.ToDecimal(previouslyCreditedObj, System.Globalization.CultureInfo.InvariantCulture);

        // C. Calculate prospective credit note total using ITaxCalculator
        var taxLines = creditNote.Lines
            .Select(l => new TaxCalculationLine(l.Quantity, l.UnitPriceExclTax, l.VatRate))
            .ToList();

        var taxRequest = new TaxCalculationRequest(taxLines, creditNote.IssueDate);
        var taxResult = _taxCalculator.Calculate(taxRequest);
        var newCreditNoteTotal = taxResult.TotalPayable;

        // D. Enforce domain cumulative amount invariant
        if (!Invoice.ValidateCreditNoteAmount(
            originalInvoiceTotal,
            previouslyCreditedTotal,
            newCreditNoteTotal,
            out var error))
        {
            throw new CreditNoteValidationException(error!);
        }
    }
}
