namespace TunisiaEInvoicing.Modules.Invoicing.Persistence;

using System;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Compliance.Teif.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;

/// <summary>
/// Orchestrates placeholder XML generation, XSD validation, interim XMLDSig signing,
/// and the atomic <c>Issued -> Signed</c> transition outside the Issue transaction (ADR 0003, ADR 0007).
/// </summary>
internal sealed class SignInvoiceService : ISignInvoiceService
{
    private const string DefaultCurrency = "TND";

    private static readonly Action<ILogger, Guid, Guid, string, string, Exception?> LogInvoiceSigned =
        LoggerMessage.Define<Guid, Guid, string, string>(
            LogLevel.Information,
            new EventId(2201, "InvoiceSigned"),
            "Signed invoice {InvoiceId} for tenant {TenantId} with {SignerKind} certificate thumbprint {Thumbprint}.");

    private static readonly Action<ILogger, Guid, Guid, string, string, Exception?> LogSigningFailedSafe =
        LoggerMessage.Define<Guid, Guid, string, string>(
            LogLevel.Warning,
            new EventId(2202, "InvoiceSigningFailed"),
            "Invoice signing failed for invoice {InvoiceId}, tenant {TenantId} with code {ErrorCode} ({ExceptionType}).");

    private static readonly Action<ILogger, Guid, Guid, string, Exception?> LogFailureAuditWriteFailed =
        LoggerMessage.Define<Guid, Guid, string>(
            LogLevel.Error,
            new EventId(2203, "InvoiceSigningFailureAuditFailed"),
            "Failed to record InvoiceSigningFailed audit entry for invoice {InvoiceId}, tenant {TenantId} ({ExceptionType}).");

    private readonly InvoicingDbContext _dbContext;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ITenantContext _tenantContext;
    private readonly ISystemClock _clock;
    private readonly IAuditLogWriter _auditLogWriter;
    private readonly ITeifXmlSerializer _xmlSerializer;
    private readonly ITeifSchemaValidator _schemaValidator;
    private readonly ISigningKeyProvider _signingKeyProvider;
    private readonly IInvoiceSigner _invoiceSigner;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<SignInvoiceService> _logger;

    public SignInvoiceService(
        InvoicingDbContext dbContext,
        IUnitOfWork unitOfWork,
        ITenantContext tenantContext,
        ISystemClock clock,
        IAuditLogWriter auditLogWriter,
        ITeifXmlSerializer xmlSerializer,
        ITeifSchemaValidator schemaValidator,
        ISigningKeyProvider signingKeyProvider,
        IInvoiceSigner invoiceSigner,
        IServiceScopeFactory scopeFactory,
        ILogger<SignInvoiceService> logger)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
        _tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _auditLogWriter = auditLogWriter ?? throw new ArgumentNullException(nameof(auditLogWriter));
        _xmlSerializer = xmlSerializer ?? throw new ArgumentNullException(nameof(xmlSerializer));
        _schemaValidator = schemaValidator ?? throw new ArgumentNullException(nameof(schemaValidator));
        _signingKeyProvider = signingKeyProvider ?? throw new ArgumentNullException(nameof(signingKeyProvider));
        _invoiceSigner = invoiceSigner ?? throw new ArgumentNullException(nameof(invoiceSigner));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<SignInvoiceResult> SignAsync(Guid invoiceId, CancellationToken cancellationToken = default)
    {
        if (invoiceId == Guid.Empty)
        {
            throw new InvoiceNotFoundException();
        }

        using var activity = TunisiaEInvoicingTelemetry.StartInvoiceSign();

        // Tenant always comes strictly from ITenantContext, never from caller input (A39).
        var currentTenantId = _tenantContext.CurrentTenantId;

        await _unitOfWork.BeginTransactionAsync(cancellationToken);

        try
        {
            var currentTx = _dbContext.Database.CurrentTransaction
                ?? throw new InvalidOperationException("Cannot sign invoice outside an active transaction.");

            var conn = _dbContext.Database.GetDbConnection();
            if (conn.State != ConnectionState.Open)
            {
                await conn.OpenAsync(cancellationToken);
            }

            // 1. Acquire exclusive row lock with explicit tenant filter before loading aggregate.
            await using var lockCmd = conn.CreateCommand();
            lockCmd.Transaction = currentTx.GetDbTransaction();
            lockCmd.CommandText = @"
SELECT status
FROM invoicing.invoices
WHERE id = @invoiceId AND tenant_id = @tenantId
FOR UPDATE;";

            var pInvoiceId = lockCmd.CreateParameter();
            pInvoiceId.ParameterName = "@invoiceId";
            pInvoiceId.Value = invoiceId;
            lockCmd.Parameters.Add(pInvoiceId);

            var pTenantId = lockCmd.CreateParameter();
            pTenantId.ParameterName = "@tenantId";
            pTenantId.Value = currentTenantId.Value;
            lockCmd.Parameters.Add(pTenantId);

            var statusObj = await lockCmd.ExecuteScalarAsync(cancellationToken);
            if (statusObj is null or DBNull)
            {
                throw new InvoiceNotFoundException();
            }

            var lockedStatus = (InvoiceStatus)Convert.ToInt16(statusObj, CultureInfo.InvariantCulture);
            if (lockedStatus != InvoiceStatus.Issued)
            {
                throw new InvoiceNotIssuedException(lockedStatus.ToString());
            }

            // 2. Load invoice aggregate with lines under the EF Core tenant global query filter.
            var invoice = await _dbContext.Invoices
                .Include(i => i.Lines)
                .FirstOrDefaultAsync(i => i.Id == new InvoiceId(invoiceId), cancellationToken);

            if (invoice is null)
            {
                throw new InvoiceNotFoundException();
            }

            if (invoice.Status != InvoiceStatus.Issued)
            {
                throw new InvoiceNotIssuedException(invoice.Status.ToString());
            }

            // 3. Recompute and verify business content hash (V1/V2).
            if (invoice.Number is null ||
                invoice.Totals is null ||
                !invoice.VerifyContentHash() ||
                invoice.Totals.LineResults.Count != invoice.Lines.Count)
            {
                throw new InvoiceIntegrityException();
            }

            // 4. Map, serialize to placeholder XML, and validate against embedded XSD.
            var teifModel = MapToTeifModel(invoice);
            var unsignedXml = _xmlSerializer.Serialize(teifModel);
            var validation = _schemaValidator.Validate(unsignedXml);
            if (!validation.IsValid)
            {
                throw new SigningFailedException();
            }

            // 5. Obtain tenant signing material and sign (signer runs immediate verifier self-check).
            byte[] signedBytes;
            string thumbprint;
            SignerKind signerKind;
            using (var material = _signingKeyProvider.GetSigningKey(currentTenantId.Value))
            {
                thumbprint = material.CertificateThumbprint;
                signerKind = material.SignerKind;
                signedBytes = _invoiceSigner.Sign(unsignedXml, material);
            }

            // 6. Transition Issued -> Signed, persist signed bytes + signer identity once, write InvoiceSigned audit, and commit.
            var signedAt = _clock.UtcNow;
            invoice.AttachSignedDocument(signedBytes, signedAt, thumbprint, signerKind.ToString());
            await _dbContext.SaveChangesAsync(cancellationToken);

            await _auditLogWriter.WriteAsync(new AuditEntry(
                Id: Guid.NewGuid(),
                TenantId: currentTenantId.Value,
                EntityType: "Invoice",
                EntityId: invoice.Id.Value.ToString(),
                Action: "InvoiceSigned",
                Details: $"SignerKind={signerKind};CertificateThumbprint={thumbprint}",
                Timestamp: signedAt), cancellationToken);

            await _unitOfWork.CommitAsync(cancellationToken);

            TunisiaEInvoicingTelemetry.RecordInvoiceSigned(activity, signerKind.ToString());

            LogInvoiceSigned(_logger, invoice.Id.Value, currentTenantId.Value, signerKind.ToString(), thumbprint, null);

            return new SignInvoiceResult(
                invoice.Id.Value,
                signedAt,
                thumbprint,
                signerKind.ToString());
        }
        catch (Exception ex) when (ex is InvoiceNotFoundException or InvoiceNotIssuedException)
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            _dbContext.ChangeTracker.Clear();
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            _dbContext.ChangeTracker.Clear();
            throw;
        }
        catch (Exception ex)
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            _dbContext.ChangeTracker.Clear();

            var (errorCode, toThrow) = ClassifyFailure(ex);
            TunisiaEInvoicingTelemetry.RecordInvoiceSigningFailed(activity, errorCode);
            LogSigningFailedSafe(_logger, invoiceId, currentTenantId.Value, errorCode, ex.GetType().Name, null);
            await TryRecordFailureAuditAsync(currentTenantId.Value, invoiceId, errorCode);
            throw toThrow;
        }
    }

    private static TeifInvoiceModel MapToTeifModel(Invoice invoice)
    {
        var kind = invoice.Kind == DocumentKind.CreditNote
            ? TeifDocumentKind.CreditNote
            : TeifDocumentKind.Invoice;

        var formatVersion = invoice.GetContentHashFormatVersion();

        var lines = new TeifInvoiceLineModel[invoice.Lines.Count];
        for (var i = 0; i < invoice.Lines.Count; i++)
        {
            var line = invoice.Lines[i];
            var lineResult = invoice.Totals!.LineResults[i];
            lines[i] = new TeifInvoiceLineModel(
                line.Description,
                line.Quantity,
                line.UnitPriceExclTax,
                line.VatRate,
                lineResult.NetAmount,
                lineResult.VatAmount);
        }

        var vatSummaries = invoice.Totals!.VatSummaries
            .OrderBy(s => s.VatRate)
            .Select(s => new TeifVatSummaryModel(s.VatRate, s.TaxableAmount, s.VatAmount))
            .ToArray();

        return new TeifInvoiceModel(
            Number: invoice.Number!.Value,
            Kind: kind,
            IssueDate: invoice.IssueDate,
            OriginalInvoiceNumber: invoice.OriginalInvoiceNumber?.Value,
            Currency: DefaultCurrency,
            Supplier: new TeifSupplierModel(
                invoice.SupplierMatriculeFiscal,
                invoice.SupplierLegalName,
                invoice.SupplierAddress),
            Customer: new TeifCustomerModel(
                invoice.Customer.Name,
                invoice.Customer.Address,
                invoice.Customer.MatriculeFiscal),
            Lines: lines,
            VatSummaries: vatSummaries,
            Totals: new TeifInvoiceTotalsModel(
                invoice.Totals.TotalExclTax,
                invoice.Totals.TotalVat,
                invoice.Totals.FiscalStamp,
                invoice.Totals.TotalPayable),
            ContentHash: invoice.ContentHash!,
            ContentHashFormatVersion: formatVersion);
    }

    private static (string ErrorCode, Exception ExceptionToThrow) ClassifyFailure(Exception ex) => ex switch
    {
        SigningKeyUnavailableException keyEx => (SigningKeyUnavailableException.ErrorCode, keyEx),
        InvoiceIntegrityException integrityEx => (InvoiceIntegrityException.ErrorCode, integrityEx),
        SigningFailedException signingEx => (SigningFailedException.ErrorCode, signingEx),
        _ => (SigningFailedException.ErrorCode, new SigningFailedException())
    };

    private async Task TryRecordFailureAuditAsync(Guid tenantId, Guid invoiceId, string errorCode)
    {
        try
        {
            var entry = new AuditEntry(
                Id: Guid.NewGuid(),
                TenantId: tenantId,
                EntityType: "Invoice",
                EntityId: invoiceId.ToString(),
                Action: "InvoiceSigningFailed",
                Details: errorCode,
                Timestamp: _clock.UtcNow);

            await using var scope = _scopeFactory.CreateAsyncScope();
            var auditUow = scope.ServiceProvider.GetService<IUnitOfWork>();
            var auditWriter = scope.ServiceProvider.GetRequiredService<IAuditLogWriter>();

            if (auditUow is not null)
            {
                await auditUow.BeginTransactionAsync(CancellationToken.None);
                try
                {
                    await auditWriter.WriteAsync(entry, CancellationToken.None);
                    await auditUow.CommitAsync(CancellationToken.None);
                }
                catch
                {
                    await auditUow.RollbackAsync(CancellationToken.None);
                    throw;
                }
            }
            else
            {
                await auditWriter.WriteAsync(entry, CancellationToken.None);
            }
        }
        catch (Exception auditEx)
        {
            // Log safe failure metadata and rethrow the original signing error from caller.
            LogFailureAuditWriteFailed(_logger, invoiceId, tenantId, auditEx.GetType().Name, null);
        }
    }
}
