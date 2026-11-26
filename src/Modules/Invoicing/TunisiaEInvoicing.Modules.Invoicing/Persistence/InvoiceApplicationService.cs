namespace TunisiaEInvoicing.Modules.Invoicing.Persistence;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Taxation.Contracts;

internal sealed class InvoiceApplicationService : IInvoiceApplicationService
{
    private static readonly Action<ILogger, Guid, Guid, InvoiceStatus, Exception?> LogDraftCreated =
        LoggerMessage.Define<Guid, Guid, InvoiceStatus>(
            LogLevel.Information,
            new EventId(201, "DraftCreated"),
            "Created invoice draft {InvoiceId} for tenant {TenantId} with status {Status}");

    private static readonly Action<ILogger, Guid, Guid, InvoiceStatus, Exception?> LogDraftUpdated =
        LoggerMessage.Define<Guid, Guid, InvoiceStatus>(
            LogLevel.Information,
            new EventId(202, "DraftUpdated"),
            "Updated invoice draft {InvoiceId} for tenant {TenantId} with status {Status}");

    private static readonly Action<ILogger, Guid, Guid, Guid, InvoiceStatus, Exception?> LogCreditNoteDraftCreated =
        LoggerMessage.Define<Guid, Guid, Guid, InvoiceStatus>(
            LogLevel.Information,
            new EventId(203, "CreditNoteDraftCreated"),
            "Created credit note draft {InvoiceId} for original {OriginalInvoiceId} tenant {TenantId} status {Status}");

    private readonly InvoicingDbContext _dbContext;
    private readonly IUnitOfWork _unitOfWork;
    private readonly ITaxCalculator _taxCalculator;
    private readonly IMatriculeFiscalValidator _matriculeValidator;
    private readonly ISystemClock _clock;
    private readonly IAuditLogWriter _auditLogWriter;
    private readonly ITenantContext _tenantContext;
    private readonly ILogger<InvoiceApplicationService> _logger;

    public InvoiceApplicationService(
        InvoicingDbContext dbContext,
        IUnitOfWork unitOfWork,
        ITaxCalculator taxCalculator,
        IMatriculeFiscalValidator matriculeValidator,
        ISystemClock clock,
        IAuditLogWriter auditLogWriter,
        ITenantContext tenantContext,
        ILogger<InvoiceApplicationService> logger)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
        _taxCalculator = taxCalculator ?? throw new ArgumentNullException(nameof(taxCalculator));
        _matriculeValidator = matriculeValidator ?? throw new ArgumentNullException(nameof(matriculeValidator));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _auditLogWriter = auditLogWriter ?? throw new ArgumentNullException(nameof(auditLogWriter));
        _tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<InvoiceDetailContractDto> CreateDraftAsync(
        CreateDraftInvoiceCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var tenantId = _tenantContext.CurrentTenantId;
        var (normalizedSupplierMf, normalizedCustomerMf, taxResult) = ValidateDomainRules(
            command.IssueDate,
            command.SupplierMatriculeFiscal,
            command.Customer.MatriculeFiscal,
            command.Lines);

        var customer = new Customer(
            command.Customer.Name.Trim(),
            command.Customer.Address.Trim(),
            normalizedCustomerMf);

        var invoice = Invoice.CreateDraft(
            tenantId,
            command.IssueDate,
            normalizedSupplierMf,
            customer);

        foreach (var line in command.Lines)
        {
            invoice.AddLine(new InvoiceLine(
                Guid.NewGuid(),
                line.Description.Trim(),
                line.Quantity,
                line.UnitPriceExclTax,
                line.VatRate));
        }

        await PersistWriteInTransactionAsync(
            invoice,
            action: "DraftCreated",
            details: $"Invoice {invoice.Id.Value} draft created (lines={invoice.Lines.Count})",
            addNewEntity: true,
            cancellationToken);

        var version = _dbContext.Entry(invoice).Property<uint>("xmin").CurrentValue;

        LogDraftCreated(_logger, invoice.Id.Value, tenantId.Value, invoice.Status, null);

        return MapDetail(invoice, version, taxResult);
    }

    public async Task<InvoiceDetailContractDto?> GetByIdAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        _ = _tenantContext.CurrentTenantId;

        var row = await _dbContext.Invoices
            .AsNoTracking()
            .Where(i => i.Id == new InvoiceId(invoiceId))
            .Select(i => new ProjectedInvoiceDetail(
                i.Id.Value,
                i.Kind,
                i.Status,
                i.Number != null ? i.Number.Value : null,
                i.OriginalInvoiceNumber != null ? i.OriginalInvoiceNumber.Value : null,
                i.IssueDate,
                i.IssuedAt,
                i.SupplierMatriculeFiscal,
                new InvoiceCustomerContractDto(
                    i.Customer.Name,
                    i.Customer.Address,
                    i.Customer.MatriculeFiscal),
                i.Lines.Select(l => new ProjectedLine(
                    l.Id,
                    l.Description,
                    l.Quantity,
                    l.UnitPriceExclTax,
                    l.VatRate)).ToList(),
                i.Totals,
                i.ContentHash,
                EF.Property<uint>(i, "xmin")))
            .FirstOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            return null;
        }

        var taxResult = row.Totals is null ? TryCalculatePreviewTotals(row.Lines, row.IssueDate) : null;
        return MapProjectedDetail(row, taxResult);
    }

    public async Task<InvoicePageContractDto> ListAsync(
        InvoiceListQuery query,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        _ = _tenantContext.CurrentTenantId;

        var filtered = _dbContext.Invoices.AsNoTracking();

        if (!string.IsNullOrWhiteSpace(query.Status) &&
            Enum.TryParse<InvoiceStatus>(query.Status.Trim(), ignoreCase: true, out var statusFilter))
        {
            filtered = filtered.Where(i => i.Status == statusFilter);
        }

        if (!string.IsNullOrWhiteSpace(query.Kind) &&
            Enum.TryParse<DocumentKind>(query.Kind.Trim(), ignoreCase: true, out var kindFilter))
        {
            filtered = filtered.Where(i => i.Kind == kindFilter);
        }

        if (query.IssueDateFrom.HasValue)
        {
            filtered = filtered.Where(i => i.IssueDate >= query.IssueDateFrom.Value);
        }

        if (query.IssueDateTo.HasValue)
        {
            filtered = filtered.Where(i => i.IssueDate <= query.IssueDateTo.Value);
        }

        if (!string.IsNullOrWhiteSpace(query.CustomerName))
        {
            var escaped = EscapeLikePattern(query.CustomerName.Trim());
            filtered = filtered.Where(i => EF.Functions.ILike(i.Customer.Name, $"%{escaped}%", "\\"));
        }

        var total = await filtered.CountAsync(cancellationToken);

        // Deterministic sort: IssueDate DESC, then Id DESC [ADR 0006]
        var rows = await filtered
            .OrderByDescending(i => i.IssueDate)
            .ThenByDescending(i => i.Id)
            .Skip((query.Page - 1) * query.PageSize)
            .Take(query.PageSize)
            .Select(i => new ProjectedInvoiceSummary(
                i.Id.Value,
                i.Kind,
                i.Status,
                i.Number != null ? i.Number.Value : null,
                i.OriginalInvoiceNumber != null ? i.OriginalInvoiceNumber.Value : null,
                i.IssueDate,
                i.IssuedAt,
                i.SupplierMatriculeFiscal,
                new InvoiceCustomerContractDto(
                    i.Customer.Name,
                    i.Customer.Address,
                    i.Customer.MatriculeFiscal),
                i.Lines.Select(l => new ProjectedLine(
                    l.Id,
                    l.Description,
                    l.Quantity,
                    l.UnitPriceExclTax,
                    l.VatRate)).ToList(),
                i.Totals,
                EF.Property<uint>(i, "xmin")))
            .ToListAsync(cancellationToken);

        var items = rows.Select(r =>
        {
            InvoiceTotalsContractDto? totalsDto;
            if (r.Totals is not null)
            {
                totalsDto = MapSealedTotals(r.Totals);
            }
            else
            {
                var preview = TryCalculatePreviewTotals(r.Lines, r.IssueDate);
                totalsDto = preview is not null ? MapTaxResultTotals(preview) : null;
            }

            return new InvoiceSummaryContractDto(
                r.Id,
                r.Kind.ToString(),
                r.Status.ToString(),
                r.Number,
                r.OriginalInvoiceNumber,
                r.IssueDate,
                r.IssuedAt,
                r.SupplierMatriculeFiscal,
                r.Customer,
                totalsDto,
                r.ConcurrencyToken);
        }).ToList();

        return new InvoicePageContractDto(items, query.Page, query.PageSize, total);
    }

    public async Task<InvoiceDetailContractDto?> ReplaceDraftAsync(
        ReplaceDraftInvoiceCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var tenantId = _tenantContext.CurrentTenantId;
        var (normalizedSupplierMf, normalizedCustomerMf, taxResult) = ValidateDomainRules(
            command.IssueDate,
            command.SupplierMatriculeFiscal,
            command.Customer.MatriculeFiscal,
            command.Lines);

        var invoice = await _dbContext.Invoices
            .Include(i => i.Lines)
            .FirstOrDefaultAsync(i => i.Id == new InvoiceId(command.InvoiceId), cancellationToken);

        if (invoice is null)
        {
            return null;
        }

        if (invoice.Status != InvoiceStatus.Draft)
        {
            throw new InvalidInvoiceStateTransitionException(invoice.Status, nameof(ReplaceDraftAsync));
        }

        var currentXmin = _dbContext.Entry(invoice).Property<uint>("xmin").CurrentValue;
        if (currentXmin != command.ExpectedVersion)
        {
            throw new DraftConcurrencyException($"Invoice '{command.InvoiceId}' was concurrently modified.");
        }

        _dbContext.Entry(invoice).Property<uint>("xmin").OriginalValue = command.ExpectedVersion;

        invoice.SetIssueDate(command.IssueDate);
        invoice.SetSupplierMatriculeFiscal(normalizedSupplierMf);
        invoice.SetCustomer(new Customer(
            command.Customer.Name.Trim(),
            command.Customer.Address.Trim(),
            normalizedCustomerMf));

        var existingLines = invoice.Lines.ToList();
        foreach (var existingLine in existingLines)
        {
            invoice.RemoveLine(existingLine.Id);
            _dbContext.InvoiceLines.Remove(existingLine);
        }

        foreach (var line in command.Lines)
        {
            var newLine = new InvoiceLine(
                Guid.NewGuid(),
                line.Description.Trim(),
                line.Quantity,
                line.UnitPriceExclTax,
                line.VatRate);
            invoice.AddLine(newLine);
            _dbContext.Entry(newLine).Property<InvoiceId>("InvoiceId").CurrentValue = invoice.Id;
            _dbContext.Entry(newLine).State = EntityState.Added;
        }

        // Force PostgreSQL UPDATE on parent row so WHERE xmin=@expected executes and xmin advances
        // even when only child lines were modified.
        _dbContext.Entry(invoice).Property(i => i.IssueDate).IsModified = true;

        await PersistWriteInTransactionAsync(
            invoice,
            action: "DraftUpdated",
            details: $"Invoice {invoice.Id.Value} draft updated (lines={invoice.Lines.Count})",
            addNewEntity: false,
            cancellationToken);

        var newVersion = _dbContext.Entry(invoice).Property<uint>("xmin").CurrentValue;

        LogDraftUpdated(_logger, invoice.Id.Value, tenantId.Value, invoice.Status, null);

        return MapDetail(invoice, newVersion, taxResult);
    }

    public async Task<InvoiceDetailContractDto?> CreateCreditNoteDraftAsync(
        CreateCreditNoteDraftCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var tenantId = _tenantContext.CurrentTenantId;
        var taxResult = CalculateTaxesForLines(command.IssueDate, command.Lines);

        var originalInvoice = await _dbContext.Invoices
            .AsNoTracking()
            .FirstOrDefaultAsync(i => i.Id == new InvoiceId(command.OriginalInvoiceId), cancellationToken);

        if (originalInvoice is null)
        {
            return null;
        }

        // Domain invariant: enforces Issued+ status, non-CreditNote kind, and matching supplier/customer [A15]
        var creditNote = Invoice.CreateCreditNote(
            tenantId,
            originalInvoice,
            command.IssueDate,
            originalInvoice.SupplierMatriculeFiscal,
            originalInvoice.Customer);

        foreach (var line in command.Lines)
        {
            creditNote.AddLine(new InvoiceLine(
                Guid.NewGuid(),
                line.Description.Trim(),
                line.Quantity,
                line.UnitPriceExclTax,
                line.VatRate));
        }

        await PersistWriteInTransactionAsync(
            creditNote,
            action: "CreditNoteDraftCreated",
            details: $"CreditNote {creditNote.Id.Value} draft created for original={originalInvoice.Id.Value} (lines={creditNote.Lines.Count})",
            addNewEntity: true,
            cancellationToken);

        var version = _dbContext.Entry(creditNote).Property<uint>("xmin").CurrentValue;

        LogCreditNoteDraftCreated(_logger, creditNote.Id.Value, originalInvoice.Id.Value, tenantId.Value, creditNote.Status, null);

        return MapDetail(creditNote, version, taxResult);
    }

    private async Task PersistWriteInTransactionAsync(
        Invoice invoice,
        string action,
        string details,
        bool addNewEntity,
        CancellationToken cancellationToken)
    {
        await _unitOfWork.BeginTransactionAsync(cancellationToken);

        try
        {
            if (addNewEntity)
            {
                _dbContext.Invoices.Add(invoice);
            }

            await _dbContext.SaveChangesAsync(cancellationToken);

            await _auditLogWriter.WriteAsync(new AuditEntry(
                Id: Guid.NewGuid(),
                TenantId: invoice.TenantId.Value,
                EntityType: "Invoice",
                EntityId: invoice.Id.Value.ToString(),
                Action: action,
                Details: details,
                Timestamp: _clock.UtcNow), cancellationToken);

            await _unitOfWork.CommitAsync(cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            throw new DraftConcurrencyException($"Invoice '{invoice.Id.Value}' was concurrently modified.");
        }
        catch
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    private (string SupplierMf, string? CustomerMf, TaxCalculationResult TaxResult) ValidateDomainRules(
        DateOnly issueDate,
        string supplierMatriculeFiscal,
        string? customerMatriculeFiscal,
        IReadOnlyList<InvoiceLineCommand> lines)
    {
        var validationErrors = new List<string>();

        var supplierValidation = _matriculeValidator.Validate(supplierMatriculeFiscal);
        if (!supplierValidation.IsValid)
        {
            validationErrors.Add($"Supplier Matricule Fiscal is invalid: {supplierValidation.Error}");
        }

        string? normalizedCustomerMf = null;
        if (!string.IsNullOrWhiteSpace(customerMatriculeFiscal))
        {
            var customerValidation = _matriculeValidator.Validate(customerMatriculeFiscal);
            if (!customerValidation.IsValid)
            {
                validationErrors.Add($"Customer Matricule Fiscal is invalid: {customerValidation.Error}");
            }
            else
            {
                normalizedCustomerMf = customerValidation.CanonicalValue;
            }
        }

        if (validationErrors.Count > 0)
        {
            throw new InvoiceValidationException(validationErrors);
        }

        var taxResult = CalculateTaxesForLines(issueDate, lines);
        return (supplierValidation.CanonicalValue!, normalizedCustomerMf, taxResult);
    }

    private TaxCalculationResult CalculateTaxesForLines(DateOnly issueDate, IReadOnlyList<InvoiceLineCommand> lines)
    {
        var taxLines = lines
            .Select(l => new TaxCalculationLine(l.Quantity, l.UnitPriceExclTax, l.VatRate))
            .ToList();

        return _taxCalculator.Calculate(new TaxCalculationRequest(taxLines, issueDate));
    }

    private TaxCalculationResult? TryCalculatePreviewTotals(IReadOnlyList<ProjectedLine> lines, DateOnly issueDate)
    {
        if (lines.Count == 0)
        {
            return null;
        }

        try
        {
            var taxLines = lines
                .Select(l => new TaxCalculationLine(l.Quantity, l.UnitPriceExclTax, l.VatRate))
                .ToList();

            return _taxCalculator.Calculate(new TaxCalculationRequest(taxLines, issueDate));
        }
        catch (TaxCalculationException)
        {
            return null;
        }
    }

    private static string EscapeLikePattern(string input)
    {
        return input
            .Replace("\\", "\\\\", StringComparison.Ordinal)
            .Replace("%", "\\%", StringComparison.Ordinal)
            .Replace("_", "\\_", StringComparison.Ordinal);
    }

    private static InvoiceDetailContractDto MapDetail(
        Invoice invoice,
        uint concurrencyToken,
        TaxCalculationResult previewTaxResult)
    {
        var lineDtos = invoice.Lines
            .Select((l, index) =>
            {
                var lineTax = previewTaxResult.LineResults.ElementAtOrDefault(index);
                return new InvoiceLineContractDto(
                    l.Id,
                    l.Description,
                    l.Quantity,
                    l.UnitPriceExclTax,
                    l.VatRate,
                    lineTax?.NetAmount ?? 0m,
                    lineTax?.VatAmount ?? 0m);
            })
            .ToList();

        var totalsDto = invoice.Totals is not null
            ? MapSealedTotals(invoice.Totals)
            : MapTaxResultTotals(previewTaxResult);

        return new InvoiceDetailContractDto(
            invoice.Id.Value,
            invoice.Kind.ToString(),
            invoice.Status.ToString(),
            invoice.Number?.Value,
            invoice.OriginalInvoiceNumber?.Value,
            invoice.IssueDate,
            invoice.IssuedAt,
            invoice.SupplierMatriculeFiscal,
            new InvoiceCustomerContractDto(
                invoice.Customer.Name,
                invoice.Customer.Address,
                invoice.Customer.MatriculeFiscal),
            lineDtos,
            totalsDto,
            invoice.ContentHash,
            concurrencyToken);
    }

    private static InvoiceDetailContractDto MapProjectedDetail(
        ProjectedInvoiceDetail row,
        TaxCalculationResult? previewTaxResult)
    {
        var lineDtos = row.Lines
            .Select((l, index) =>
            {
                var lineTax = row.Totals is not null
                    ? row.Totals.LineResults.ElementAtOrDefault(index)
                    : previewTaxResult?.LineResults.ElementAtOrDefault(index);

                return new InvoiceLineContractDto(
                    l.Id,
                    l.Description,
                    l.Quantity,
                    l.UnitPriceExclTax,
                    l.VatRate,
                    lineTax?.NetAmount ?? 0m,
                    lineTax?.VatAmount ?? 0m);
            })
            .ToList();

        InvoiceTotalsContractDto? totalsDto = null;
        if (row.Totals is not null)
        {
            totalsDto = MapSealedTotals(row.Totals);
        }
        else if (previewTaxResult is not null)
        {
            totalsDto = MapTaxResultTotals(previewTaxResult);
        }

        return new InvoiceDetailContractDto(
            row.Id,
            row.Kind.ToString(),
            row.Status.ToString(),
            row.Number,
            row.OriginalInvoiceNumber,
            row.IssueDate,
            row.IssuedAt,
            row.SupplierMatriculeFiscal,
            row.Customer,
            lineDtos,
            totalsDto,
            row.ContentHash,
            row.ConcurrencyToken);
    }

    private static InvoiceTotalsContractDto MapSealedTotals(InvoiceTotals totals)
    {
        return new InvoiceTotalsContractDto(
            totals.VatSummaries
                .Select(v => new InvoiceVatSummaryContractDto(v.VatRate, v.TaxableAmount, v.VatAmount))
                .ToList(),
            totals.TotalExclTax,
            totals.TotalVat,
            totals.FiscalStamp,
            totals.TotalPayable);
    }

    private static InvoiceTotalsContractDto MapTaxResultTotals(TaxCalculationResult taxResult)
    {
        return new InvoiceTotalsContractDto(
            taxResult.VatSummaries
                .Select(v => new InvoiceVatSummaryContractDto(v.VatRate, v.TaxableAmount, v.VatAmount))
                .ToList(),
            taxResult.TotalExclTax,
            taxResult.TotalVat,
            taxResult.FiscalStamp,
            taxResult.TotalPayable);
    }

    private sealed record ProjectedLine(
        Guid Id,
        string Description,
        decimal Quantity,
        decimal UnitPriceExclTax,
        decimal VatRate);

    private sealed record ProjectedInvoiceSummary(
        Guid Id,
        DocumentKind Kind,
        InvoiceStatus Status,
        string? Number,
        string? OriginalInvoiceNumber,
        DateOnly IssueDate,
        DateTimeOffset? IssuedAt,
        string SupplierMatriculeFiscal,
        InvoiceCustomerContractDto Customer,
        IReadOnlyList<ProjectedLine> Lines,
        InvoiceTotals? Totals,
        uint ConcurrencyToken);

    private sealed record ProjectedInvoiceDetail(
        Guid Id,
        DocumentKind Kind,
        InvoiceStatus Status,
        string? Number,
        string? OriginalInvoiceNumber,
        DateOnly IssueDate,
        DateTimeOffset? IssuedAt,
        string SupplierMatriculeFiscal,
        InvoiceCustomerContractDto Customer,
        IReadOnlyList<ProjectedLine> Lines,
        InvoiceTotals? Totals,
        string? ContentHash,
        uint ConcurrencyToken);
}
