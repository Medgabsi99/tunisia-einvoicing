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

        using var activity = TunisiaEInvoicingTelemetry.StartInvoiceIssue();

        if (_tenantContext.CurrentTenantId.Value != command.TenantId)
        {
            throw new InvalidOperationException(
                $"Cross-tenant access violation: Current tenant is '{_tenantContext.CurrentTenantId.Value}', command specifies '{command.TenantId}'.");
        }

        // UnitOfWork uses IsolationLevel.ReadCommitted (PostgreSQL/Npgsql default for BeginTransactionAsync),
        // which ensures row-level locks (SELECT ... FOR UPDATE) take effect immediately while allowing
        // concurrent transactions to queue without serialization anomalies.
        await _unitOfWork.BeginTransactionAsync(cancellationToken);

        try
        {
            var currentTx = _dbContext.Database.CurrentTransaction
                ?? throw new InvalidOperationException("Cannot issue invoice outside an active transaction.");

            var conn = _dbContext.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
            {
                await conn.OpenAsync(cancellationToken);
            }

            // 1. Lock the draft row in PostgreSQL (SELECT ... FOR UPDATE) before loading it
            await using var lockDraftCmd = conn.CreateCommand();
            lockDraftCmd.Transaction = currentTx.GetDbTransaction();
            lockDraftCmd.CommandText = @"
SELECT status
FROM invoicing.invoices
WHERE id = @invoiceId AND tenant_id = @tenantId
FOR UPDATE;";

            var pDraftId = lockDraftCmd.CreateParameter();
            pDraftId.ParameterName = "@invoiceId";
            pDraftId.Value = command.InvoiceId;
            lockDraftCmd.Parameters.Add(pDraftId);

            var pDraftTenant = lockDraftCmd.CreateParameter();
            pDraftTenant.ParameterName = "@tenantId";
            pDraftTenant.Value = command.TenantId;
            lockDraftCmd.Parameters.Add(pDraftTenant);

            var draftStatusObj = await lockDraftCmd.ExecuteScalarAsync(cancellationToken);
            if (draftStatusObj is null or DBNull)
            {
                await _unitOfWork.RollbackAsync(CancellationToken.None);
                return new IssueInvoiceResult(false, null, "Invoice not found or does not belong to the current tenant.");
            }

            var draftStatus = (InvoiceStatus)Convert.ToInt16(draftStatusObj, System.Globalization.CultureInfo.InvariantCulture);
            if (draftStatus != InvoiceStatus.Draft)
            {
                await _unitOfWork.RollbackAsync(CancellationToken.None);
                return new IssueInvoiceResult(false, null, $"Invoice is not in Draft state (current: {draftStatus}).");
            }

            // Load draft invoice aggregate with lines under tenant filter
            var invoice = await _dbContext.Invoices
                .Include(i => i.Lines)
                .FirstOrDefaultAsync(i => i.Id == new InvoiceId(command.InvoiceId), cancellationToken);

            if (invoice is null)
            {
                await _unitOfWork.RollbackAsync(CancellationToken.None);
                return new IssueInvoiceResult(false, null, "Invoice not found or does not belong to the current tenant.");
            }

            if (invoice.Status != InvoiceStatus.Draft)
            {
                await _unitOfWork.RollbackAsync(CancellationToken.None);
                return new IssueInvoiceResult(false, null, $"Invoice is not in Draft state (current: {invoice.Status}).");
            }

            // 2. If Credit Note, keep original invoice's supplier and run cumulative checks with row lock on original.
            // If regular Invoice draft, lock tenant_profiles FOR SHARE and re-snapshot current supplier identity
            // BEFORE numbering so concurrent PUT /tenant/profile (FOR UPDATE) serializes cleanly.
            if (invoice.Kind == DocumentKind.CreditNote)
            {
                if (invoice.OriginalInvoiceNumber is null)
                {
                    throw new CreditNoteValidationException("Credit note must reference an original invoice number.");
                }

                await ValidateCreditNoteCumulativeAmountAsync(invoice, cancellationToken);
            }
            else
            {
                await RefreshSupplierFromProfileWithShareLockAsync(invoice, conn, currentTx.GetDbTransaction(), cancellationToken);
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

            TunisiaEInvoicingTelemetry.RecordInvoiceIssued(activity, invoice.Kind.ToString());

            return new IssueInvoiceResult(true, invoiceNumber.Value, null);
        }
        // Defence in depth: row lock (SELECT ... FOR UPDATE) normally prevents concurrency conflicts.
        catch (DbUpdateConcurrencyException)
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            return new IssueInvoiceResult(false, null, "Invoice was concurrently modified.");
        }
        catch
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    internal async Task ValidateCreditNoteCumulativeAmountAsync(
        Invoice creditNote,
        CancellationToken cancellationToken)
    {
        var currentTx = _dbContext.Database.CurrentTransaction
            ?? throw new InvalidOperationException("Cannot execute credit note validation outside an active transaction.");

        var conn = _dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(cancellationToken);
        }

        // A. Lock original invoice row (SELECT ... FOR UPDATE) and verify kind & status
        await using var lockCmd = conn.CreateCommand();
        lockCmd.Transaction = currentTx.GetDbTransaction();

        lockCmd.CommandText = @"
SELECT kind, status, total_payable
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

        decimal originalInvoiceTotal;
        await using (var reader = await lockCmd.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                throw new CreditNoteValidationException(
                    $"Original invoice '{creditNote.OriginalInvoiceNumber.Value}' was not found for tenant '{creditNote.TenantId.Value}'.");
            }

            var kind = (DocumentKind)reader.GetInt16(reader.GetOrdinal("kind"));
            var status = (InvoiceStatus)reader.GetInt16(reader.GetOrdinal("status"));
            originalInvoiceTotal = reader.GetDecimal(reader.GetOrdinal("total_payable"));

            if (kind != DocumentKind.Invoice)
            {
                throw new CreditNoteValidationException(
                    $"Original document '{creditNote.OriginalInvoiceNumber.Value}' is a credit note, not an invoice.");
            }

            if (status is InvoiceStatus.Draft or InvoiceStatus.Rejected)
            {
                throw new CreditNoteValidationException(
                    $"Original invoice '{creditNote.OriginalInvoiceNumber.Value}' is in Draft/Rejected state (current status: {status}).");
            }
        }

        // B. Sum already-issued credit notes for this original invoice
        // [ASSUMPTION A26]: Total payable (incl. tax and stamp) is the basis; rejected credit notes (status=6) do not consume balance [OPEN question 7].
        await using var sumCmd = conn.CreateCommand();
        sumCmd.Transaction = currentTx.GetDbTransaction();

        sumCmd.CommandText = @"
SELECT COALESCE(SUM(total_payable), 0)
FROM invoicing.invoices
WHERE tenant_id = @tenantId
  AND original_invoice_number = @originalNumber
  AND kind = @creditNoteKind
  AND status IN (@statusIssued, @statusSigned, @statusSubmitted, @statusRegistered);";

        var pTenant2 = sumCmd.CreateParameter();
        pTenant2.ParameterName = "@tenantId";
        pTenant2.Value = creditNote.TenantId.Value;
        sumCmd.Parameters.Add(pTenant2);

        var pOrigNum2 = sumCmd.CreateParameter();
        pOrigNum2.ParameterName = "@originalNumber";
        pOrigNum2.Value = creditNote.OriginalInvoiceNumber.Value;
        sumCmd.Parameters.Add(pOrigNum2);

        var pKind = sumCmd.CreateParameter();
        pKind.ParameterName = "@creditNoteKind";
        pKind.Value = (short)DocumentKind.CreditNote;
        sumCmd.Parameters.Add(pKind);

        var pStatusIssued = sumCmd.CreateParameter();
        pStatusIssued.ParameterName = "@statusIssued";
        pStatusIssued.Value = (short)InvoiceStatus.Issued;
        sumCmd.Parameters.Add(pStatusIssued);

        var pStatusSigned = sumCmd.CreateParameter();
        pStatusSigned.ParameterName = "@statusSigned";
        pStatusSigned.Value = (short)InvoiceStatus.Signed;
        sumCmd.Parameters.Add(pStatusSigned);

        var pStatusSubmitted = sumCmd.CreateParameter();
        pStatusSubmitted.ParameterName = "@statusSubmitted";
        pStatusSubmitted.Value = (short)InvoiceStatus.Submitted;
        sumCmd.Parameters.Add(pStatusSubmitted);

        var pStatusRegistered = sumCmd.CreateParameter();
        pStatusRegistered.ParameterName = "@statusRegistered";
        pStatusRegistered.Value = (short)InvoiceStatus.Registered;
        sumCmd.Parameters.Add(pStatusRegistered);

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

    private static async Task RefreshSupplierFromProfileWithShareLockAsync(
        Invoice invoice,
        System.Data.Common.DbConnection conn,
        System.Data.Common.DbTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var lockProfileCmd = conn.CreateCommand();
        lockProfileCmd.Transaction = transaction;
        lockProfileCmd.CommandText = @"
SELECT legal_name, matricule_fiscal, address
FROM invoicing.tenant_profiles
WHERE tenant_id = @tenantId
FOR SHARE;";

        var pTenant = lockProfileCmd.CreateParameter();
        pTenant.ParameterName = "@tenantId";
        pTenant.Value = invoice.TenantId.Value;
        lockProfileCmd.Parameters.Add(pTenant);

        await using var reader = await lockProfileCmd.ExecuteReaderAsync(cancellationToken);
        if (!await reader.ReadAsync(cancellationToken))
        {
            throw new TenantSupplierProfileMissingException();
        }

        var legalName = reader.GetString(reader.GetOrdinal("legal_name"));
        var matriculeFiscal = reader.GetString(reader.GetOrdinal("matricule_fiscal"));
        var address = reader.GetString(reader.GetOrdinal("address"));

        invoice.SetSupplierSnapshot(matriculeFiscal, legalName, address);
    }
}
