namespace TunisiaEInvoicing.Modules.Invoicing.Persistence;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;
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
    private readonly IdempotencyOptions _idempotencyOptions;
    private readonly ILogger<InvoiceApplicationService> _logger;

    public InvoiceApplicationService(
        InvoicingDbContext dbContext,
        IUnitOfWork unitOfWork,
        ITaxCalculator taxCalculator,
        IMatriculeFiscalValidator matriculeValidator,
        ISystemClock clock,
        IAuditLogWriter auditLogWriter,
        ITenantContext tenantContext,
        IOptions<IdempotencyOptions> idempotencyOptions,
        ILogger<InvoiceApplicationService> logger)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
        _taxCalculator = taxCalculator ?? throw new ArgumentNullException(nameof(taxCalculator));
        _matriculeValidator = matriculeValidator ?? throw new ArgumentNullException(nameof(matriculeValidator));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _auditLogWriter = auditLogWriter ?? throw new ArgumentNullException(nameof(auditLogWriter));
        _tenantContext = tenantContext ?? throw new ArgumentNullException(nameof(tenantContext));
        _idempotencyOptions = (idempotencyOptions ?? throw new ArgumentNullException(nameof(idempotencyOptions))).Value;
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<IdempotentCreateResult> CreateDraftAsync(
        CreateDraftInvoiceCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        const string routeTemplate = "/api/v1/invoices";
        var tenantId = _tenantContext.CurrentTenantId;
        var hasIdempotency = !string.IsNullOrEmpty(command.IdempotencyKey);

        await _unitOfWork.BeginTransactionAsync(cancellationToken);

        Guid? replayedResourceId = null;
        var replayedStatus = 201;

        try
        {
            if (hasIdempotency)
            {
                await AcquireIdempotencyLockAsync(tenantId, command.IdempotencyKey!, cancellationToken);

                var existingKey = await _dbContext.IdempotencyKeys
                    .FirstOrDefaultAsync(
                        k => k.TenantId == tenantId && k.Key == command.IdempotencyKey!,
                        cancellationToken);

                if (existingKey is not null)
                {
                    var nowCheck = _clock.UtcNow;
                    if (existingKey.ExpiresAt > nowCheck)
                    {
                        if (!string.Equals(existingKey.Method, "POST", StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(existingKey.RouteTemplate, routeTemplate, StringComparison.Ordinal) ||
                            !string.Equals(existingKey.RequestHash, command.RequestHash, StringComparison.Ordinal))
                        {
                            throw new IdempotencyKeyMismatchException();
                        }

                        replayedResourceId = existingKey.ResourceId;
                        replayedStatus = existingKey.ResponseStatus;
                    }
                    else
                    {
                        _dbContext.IdempotencyKeys.Remove(existingKey);
                        await _dbContext.SaveChangesAsync(cancellationToken);
                    }
                }
            }

            if (replayedResourceId.HasValue)
            {
                await _unitOfWork.RollbackAsync(CancellationToken.None);
            }
            else
            {
                var profile = await _dbContext.TenantProfiles
                    .AsNoTracking()
                    .FirstOrDefaultAsync(p => p.TenantId == tenantId, cancellationToken)
                    ?? throw new TenantSupplierProfileMissingException();

                ValidateIssueDateNotInFuture(command.IssueDate);

                var (normalizedCustomerMf, taxResult) = ValidateCustomerAndLines(
                    command.IssueDate,
                    command.Customer.MatriculeFiscal,
                    command.Lines);

                var customer = new Customer(
                    command.Customer.Name.Trim(),
                    command.Customer.Address.Trim(),
                    normalizedCustomerMf);

                var invoice = Invoice.CreateDraft(
                    tenantId,
                    command.IssueDate,
                    profile.MatriculeFiscal,
                    customer,
                    profile.LegalName,
                    profile.Address);

                foreach (var line in command.Lines)
                {
                    invoice.AddLine(new InvoiceLine(
                        Guid.NewGuid(),
                        line.Description.Trim(),
                        line.Quantity,
                        line.UnitPriceExclTax,
                        line.VatRate));
                }

                var now = _clock.UtcNow;

                if (hasIdempotency)
                {
                    if (string.IsNullOrWhiteSpace(command.RequestHash))
                    {
                        throw new InvalidOperationException("RequestHash is required when IdempotencyKey is specified.");
                    }

                    _dbContext.IdempotencyKeys.Add(new IdempotencyKeyEntity(
                        tenantId,
                        command.IdempotencyKey!,
                        "POST",
                        routeTemplate,
                        command.RequestHash,
                        201,
                        invoice.Id.Value,
                        now,
                        now.AddHours(24)));
                }

                _dbContext.Invoices.Add(invoice);
                await _dbContext.SaveChangesAsync(cancellationToken);

                await _auditLogWriter.WriteAsync(new AuditEntry(
                    Id: Guid.NewGuid(),
                    TenantId: invoice.TenantId.Value,
                    EntityType: "Invoice",
                    EntityId: invoice.Id.Value.ToString(),
                    Action: "DraftCreated",
                    Details: $"Invoice {invoice.Id.Value} draft created (lines={invoice.Lines.Count})",
                    Timestamp: now), cancellationToken);

                await _unitOfWork.CommitAsync(cancellationToken);

                var version = _dbContext.Entry(invoice).Property<uint>("xmin").CurrentValue;
                LogDraftCreated(_logger, invoice.Id.Value, tenantId.Value, invoice.Status, null);

                return new IdempotentCreateResult(
                    MapDetail(invoice, version, taxResult),
                    201,
                    IsReplayed: false);
            }
        }
        catch
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            throw;
        }

        var replayedInvoice = await GetByIdAsync(replayedResourceId!.Value, cancellationToken)
            ?? throw new InvalidOperationException($"Idempotent resource '{replayedResourceId.Value}' could not be loaded.");

        return new IdempotentCreateResult(replayedInvoice, replayedStatus, IsReplayed: true);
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
                i.SignedAt,
                i.SubmittedAt,
                i.TtnRegisteredAt ?? i.RegisteredAt,
                i.TtnRegistrationReference,
                i.TtnRejectionCode,
                i.SupplierMatriculeFiscal,
                i.SupplierLegalName,
                i.SupplierAddress,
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

    public async Task<SignedDocumentDownloadContractDto?> GetSignedDocumentAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default)
    {
        _ = _tenantContext.CurrentTenantId;

        var row = await _dbContext.Invoices
            .AsNoTracking()
            .Where(i => i.Id == new InvoiceId(invoiceId))
            .Select(i => new
            {
                i.Status,
                Number = i.Number != null ? i.Number.Value : null,
                i.SignedDocumentBytes
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            return null;
        }

        if (row.Status is InvoiceStatus.Draft or InvoiceStatus.Issued ||
            row.SignedDocumentBytes is null ||
            row.SignedDocumentBytes.Length == 0 ||
            string.IsNullOrWhiteSpace(row.Number))
        {
            throw new InvoiceNotSignedException(row.Status.ToString());
        }

        return new SignedDocumentDownloadContractDto(row.Number, row.SignedDocumentBytes);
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
                i.SignedAt,
                i.SubmittedAt,
                i.TtnRegisteredAt ?? i.RegisteredAt,
                i.TtnRegistrationReference,
                i.TtnRejectionCode,
                i.SupplierMatriculeFiscal,
                i.SupplierLegalName,
                i.SupplierAddress,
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
                r.ConcurrencyToken,
                r.SupplierLegalName,
                r.SupplierAddress,
                r.SignedAt,
                r.SubmittedAt,
                r.RegisteredAt,
                r.RegistrationReference,
                r.RejectionCode);
        }).ToList();

        return new InvoicePageContractDto(items, query.Page, query.PageSize, total);
    }

    public async Task<InvoiceDetailContractDto?> ReplaceDraftAsync(
        ReplaceDraftInvoiceCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var tenantId = _tenantContext.CurrentTenantId;

        var profile = await _dbContext.TenantProfiles
            .AsNoTracking()
            .FirstOrDefaultAsync(p => p.TenantId == tenantId, cancellationToken)
            ?? throw new TenantSupplierProfileMissingException();

        ValidateIssueDateNotInFuture(command.IssueDate);

        var (normalizedCustomerMf, taxResult) = ValidateCustomerAndLines(
            command.IssueDate,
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
        invoice.SetSupplierSnapshot(profile.MatriculeFiscal, profile.LegalName, profile.Address);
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

    public async Task<IdempotentCreateResult?> CreateCreditNoteDraftAsync(
        CreateCreditNoteDraftCommand command,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        const string routeTemplate = "/api/v1/invoices/{id}/credit-notes";
        var tenantId = _tenantContext.CurrentTenantId;
        var hasIdempotency = !string.IsNullOrEmpty(command.IdempotencyKey);

        await _unitOfWork.BeginTransactionAsync(cancellationToken);

        Guid? replayedResourceId = null;
        var replayedStatus = 201;

        try
        {
            if (hasIdempotency)
            {
                await AcquireIdempotencyLockAsync(tenantId, command.IdempotencyKey!, cancellationToken);

                var existingKey = await _dbContext.IdempotencyKeys
                    .FirstOrDefaultAsync(
                        k => k.TenantId == tenantId && k.Key == command.IdempotencyKey!,
                        cancellationToken);

                if (existingKey is not null)
                {
                    var nowCheck = _clock.UtcNow;
                    if (existingKey.ExpiresAt > nowCheck)
                    {
                        if (!string.Equals(existingKey.Method, "POST", StringComparison.OrdinalIgnoreCase) ||
                            !string.Equals(existingKey.RouteTemplate, routeTemplate, StringComparison.Ordinal) ||
                            !string.Equals(existingKey.RequestHash, command.RequestHash, StringComparison.Ordinal))
                        {
                            throw new IdempotencyKeyMismatchException();
                        }

                        replayedResourceId = existingKey.ResourceId;
                        replayedStatus = existingKey.ResponseStatus;
                    }
                    else
                    {
                        _dbContext.IdempotencyKeys.Remove(existingKey);
                        await _dbContext.SaveChangesAsync(cancellationToken);
                    }
                }
            }

            if (replayedResourceId.HasValue)
            {
                await _unitOfWork.RollbackAsync(CancellationToken.None);
            }
            else
            {
                ValidateIssueDateNotInFuture(command.IssueDate);

                var taxResult = CalculateTaxesForLines(command.IssueDate, command.Lines);

                var originalInvoice = await _dbContext.Invoices
                    .AsNoTracking()
                    .FirstOrDefaultAsync(i => i.Id == new InvoiceId(command.OriginalInvoiceId), cancellationToken);

                if (originalInvoice is null)
                {
                    await _unitOfWork.RollbackAsync(CancellationToken.None);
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

                var now = _clock.UtcNow;

                if (hasIdempotency)
                {
                    if (string.IsNullOrWhiteSpace(command.RequestHash))
                    {
                        throw new InvalidOperationException("RequestHash is required when IdempotencyKey is specified.");
                    }

                    _dbContext.IdempotencyKeys.Add(new IdempotencyKeyEntity(
                        tenantId,
                        command.IdempotencyKey!,
                        "POST",
                        routeTemplate,
                        command.RequestHash,
                        201,
                        creditNote.Id.Value,
                        now,
                        now.AddHours(24)));
                }

                _dbContext.Invoices.Add(creditNote);
                await _dbContext.SaveChangesAsync(cancellationToken);

                await _auditLogWriter.WriteAsync(new AuditEntry(
                    Id: Guid.NewGuid(),
                    TenantId: creditNote.TenantId.Value,
                    EntityType: "Invoice",
                    EntityId: creditNote.Id.Value.ToString(),
                    Action: "CreditNoteDraftCreated",
                    Details: $"CreditNote {creditNote.Id.Value} draft created for original={originalInvoice.Id.Value} (lines={creditNote.Lines.Count})",
                    Timestamp: now), cancellationToken);

                await _unitOfWork.CommitAsync(cancellationToken);

                var version = _dbContext.Entry(creditNote).Property<uint>("xmin").CurrentValue;
                LogCreditNoteDraftCreated(_logger, creditNote.Id.Value, originalInvoice.Id.Value, tenantId.Value, creditNote.Status, null);

                return new IdempotentCreateResult(
                    MapDetail(creditNote, version, taxResult),
                    201,
                    IsReplayed: false);
            }
        }
        catch
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            throw;
        }

        var replayedCreditNote = await GetByIdAsync(replayedResourceId!.Value, cancellationToken)
            ?? throw new InvalidOperationException($"Idempotent resource '{replayedResourceId.Value}' could not be loaded.");

        return new IdempotentCreateResult(replayedCreditNote, replayedStatus, IsReplayed: true);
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

    private void ValidateIssueDateNotInFuture(DateOnly issueDate)
    {
        // One-day tolerance handles Africa/Tunis (+01:00) offset vs UTC server clock without tzdata dependency.
        var maxAllowedDate = DateOnly.FromDateTime(_clock.UtcNow.UtcDateTime).AddDays(1);
        if (issueDate > maxAllowedDate)
        {
            throw new InvoiceIssueDateInFutureException(issueDate, maxAllowedDate);
        }
    }

    private async Task AcquireIdempotencyLockAsync(
        TenantId tenantId,
        string key,
        CancellationToken cancellationToken)
    {
        var currentTx = _dbContext.Database.CurrentTransaction
            ?? throw new InvalidOperationException("Cannot acquire idempotency lock outside an active transaction.");

        var conn = _dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(cancellationToken);
        }

        var timeoutMs = Math.Max(1, (int)Math.Ceiling(_idempotencyOptions.LockTimeout.TotalMilliseconds));

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes($"idempotency:{tenantId.Value:D}:{key}"), hash);
        var lockKey = BinaryPrimitives.ReadInt64LittleEndian(hash);

        try
        {
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = currentTx.GetDbTransaction();
            cmd.CommandText = """
                SELECT set_config('lock_timeout', @lockTimeout, true);
                SELECT pg_advisory_xact_lock(@lockKey);
                SELECT set_config('lock_timeout', '0', true);
                """;

            var timeoutParam = cmd.CreateParameter();
            timeoutParam.ParameterName = "@lockTimeout";
            timeoutParam.Value = $"{timeoutMs}ms";
            cmd.Parameters.Add(timeoutParam);

            var lockParam = cmd.CreateParameter();
            lockParam.ParameterName = "@lockKey";
            lockParam.Value = lockKey;
            cmd.Parameters.Add(lockParam);

            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            throw new IdempotencyInProgressException();
        }
    }

    private (string? CustomerMf, TaxCalculationResult TaxResult) ValidateCustomerAndLines(
        DateOnly issueDate,
        string? customerMatriculeFiscal,
        IReadOnlyList<InvoiceLineCommand> lines)
    {
        var validationErrors = new List<string>();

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
        return (normalizedCustomerMf, taxResult);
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
            concurrencyToken,
            invoice.SupplierLegalName,
            invoice.SupplierAddress,
            invoice.SignedAt,
            invoice.SubmittedAt,
            invoice.TtnRegisteredAt ?? invoice.RegisteredAt,
            invoice.TtnRegistrationReference,
            invoice.TtnRejectionCode);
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
            row.ConcurrencyToken,
            row.SupplierLegalName,
            row.SupplierAddress,
            row.SignedAt,
            row.SubmittedAt,
            row.RegisteredAt,
            row.RegistrationReference,
            row.RejectionCode);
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
        DateTimeOffset? SignedAt,
        DateTimeOffset? SubmittedAt,
        DateTimeOffset? RegisteredAt,
        string? RegistrationReference,
        string? RejectionCode,
        string SupplierMatriculeFiscal,
        string? SupplierLegalName,
        string? SupplierAddress,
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
        DateTimeOffset? SignedAt,
        DateTimeOffset? SubmittedAt,
        DateTimeOffset? RegisteredAt,
        string? RegistrationReference,
        string? RejectionCode,
        string SupplierMatriculeFiscal,
        string? SupplierLegalName,
        string? SupplierAddress,
        InvoiceCustomerContractDto Customer,
        IReadOnlyList<ProjectedLine> Lines,
        InvoiceTotals? Totals,
        string? ContentHash,
        uint ConcurrencyToken);
}
