namespace TunisiaEInvoicing.Modules.Invoicing;

using TunisiaEInvoicing.Modules.Taxation.Contracts;

/// <summary>
/// Invoice aggregate root managing lifecycle, business content immutability, and state transitions.
/// [SOURCED: Code TVA art. 18 § II (mandatory mentions), art. 18 § III.1 (uninterrupted numbering)].
/// [SOURCED: Décret 2016-1066 art. 3 (issuer signature, TTN signature, TTN reference)].
/// [ASSUMPTION A04]: Immutability after Issue; corrections via linked credit note.
/// [ASSUMPTION A09]: Draft -> Issued -> Signed -> Submitted -> Registered | Rejected.
/// [ASSUMPTION A15]: Credit notes require an active issued original invoice; Rejected cannot be credited; remaining total rule.
/// [ASSUMPTION A17]: Fiscal year equals calendar year; series code matches document kind.
/// </summary>
internal sealed class Invoice
{
    public const int MaxLines = 500;

    private static readonly HashSet<InvoiceStatus> CreditableStatuses =
    [
        InvoiceStatus.Issued,
        InvoiceStatus.Signed,
        InvoiceStatus.Submitted,
        InvoiceStatus.Registered
    ];

    private readonly List<InvoiceLine> _lines = [];
    private readonly List<object> _domainEvents = [];

    private byte[]? _signedDocumentBytes;
    private byte[]? _ttnCounterSignedBytes;
    private string? _ttnReference;
    private byte[]? _sealPayload;

    public InvoiceId Id { get; }
    public TenantId TenantId { get; }
    public DocumentKind Kind { get; }
    public InvoiceStatus Status { get; private set; }
    public InvoiceNumber? Number { get; private set; }
    public DateOnly IssueDate { get; private set; }
    public DateTimeOffset? IssuedAt { get; private set; }
    public DateTimeOffset? SignedAt { get; private set; }
    public DateTimeOffset? SubmittedAt { get; private set; }
    public DateTimeOffset? RegisteredAt { get; private set; }
    public DateTimeOffset? RejectedAt { get; private set; }
    public string SupplierMatriculeFiscal { get; private set; }
    public string? SupplierLegalName { get; private set; }
    public string? SupplierAddress { get; private set; }
    public Customer Customer { get; private set; }
    public InvoiceNumber? OriginalInvoiceNumber { get; }
    public InvoiceTotals? Totals { get; private set; }
    public string? ContentHash { get; private set; }
    public string? SignerCertificateThumbprint { get; private set; }
    public string? SignerKind { get; private set; }
    public string? TtnRegistrationReference { get; private set; }
    public string? TtnDocumentSha256 { get; private set; }
    public DateTimeOffset? TtnRegisteredAt { get; private set; }
    public string? TtnReceipt { get; private set; }
    public string? TtnGatewayKeyId { get; private set; }
    public string? TtnRejectionCode { get; private set; }
    public string? RejectionReason { get; private set; }

    public IReadOnlyList<InvoiceLine> Lines => _lines.AsReadOnly();
    public IReadOnlyList<object> DomainEvents => _domainEvents.AsReadOnly();

    public byte[]? SignedDocumentBytes => _signedDocumentBytes;
    public byte[]? TtnCounterSignedBytes => _ttnCounterSignedBytes;
    public string? TtnReference => _ttnReference;
    public byte[]? SealPayload => _sealPayload;

#pragma warning disable CS8618
    private Invoice() { }
#pragma warning restore CS8618

    private Invoice(
        InvoiceId id,
        TenantId tenantId,
        DocumentKind kind,
        DateOnly issueDate,
        string supplierMatriculeFiscal,
        Customer customer,
        InvoiceNumber? originalInvoiceNumber,
        string? supplierLegalName = null,
        string? supplierAddress = null)
    {
        Id = id;
        TenantId = tenantId;
        Kind = kind;
        IssueDate = issueDate;
        SupplierMatriculeFiscal = supplierMatriculeFiscal ?? string.Empty;
        SupplierLegalName = supplierLegalName;
        SupplierAddress = supplierAddress;
        Customer = customer;
        OriginalInvoiceNumber = originalInvoiceNumber;
        Status = InvoiceStatus.Draft;
    }

    public static Invoice CreateDraft(
        TenantId tenantId,
        DateOnly issueDate,
        string supplierMatriculeFiscal,
        Customer customer,
        string? supplierLegalName = null,
        string? supplierAddress = null)
    {
        ArgumentNullException.ThrowIfNull(customer);

        return new Invoice(
            id: InvoiceId.New(),
            tenantId: tenantId,
            kind: DocumentKind.Invoice,
            issueDate: issueDate,
            supplierMatriculeFiscal: supplierMatriculeFiscal ?? string.Empty,
            customer: customer,
            originalInvoiceNumber: null,
            supplierLegalName: supplierLegalName,
            supplierAddress: supplierAddress);
    }

    public static Invoice CreateCreditNote(
        TenantId tenantId,
        Invoice originalInvoice,
        DateOnly issueDate,
        string supplierMatriculeFiscal,
        Customer customer)
    {
        ArgumentNullException.ThrowIfNull(originalInvoice);
        ArgumentNullException.ThrowIfNull(customer);
        ArgumentException.ThrowIfNullOrWhiteSpace(supplierMatriculeFiscal);

        if (originalInvoice.TenantId != tenantId)
        {
            throw new CreditNoteValidationException("Credit note must belong to the same tenant as the original invoice.");
        }

        if (originalInvoice.Kind != DocumentKind.Invoice)
        {
            throw new CreditNoteValidationException("Cannot issue a credit note against another credit note.");
        }

        if (!CreditableStatuses.Contains(originalInvoice.Status))
        {
            throw new CreditNoteValidationException(
                $"Cannot credit an invoice in '{originalInvoice.Status}' state. Original invoice must be in an active issued state (Issued, Signed, Submitted, Registered) [ASSUMPTION A15 / OPEN question 5].");
        }

        if (originalInvoice.Number is null)
        {
            throw new CreditNoteValidationException("Original invoice does not have an assigned invoice number.");
        }

        if (!string.Equals(supplierMatriculeFiscal, originalInvoice.SupplierMatriculeFiscal, StringComparison.OrdinalIgnoreCase))
        {
            throw new CreditNoteValidationException("Credit note supplier Matricule Fiscal must match the original invoice supplier.");
        }

        if (!customer.Equals(originalInvoice.Customer))
        {
            throw new CreditNoteValidationException("Credit note customer must match the original invoice customer.");
        }

        return new Invoice(
            id: InvoiceId.New(),
            tenantId: tenantId,
            kind: DocumentKind.CreditNote,
            issueDate: issueDate,
            supplierMatriculeFiscal: supplierMatriculeFiscal,
            customer: customer,
            originalInvoiceNumber: originalInvoice.Number,
            supplierLegalName: originalInvoice.SupplierLegalName,
            supplierAddress: originalInvoice.SupplierAddress);
    }

    /// <summary>
    /// Pure domain function validating that the total credited across all credit notes of an original invoice
    /// does not exceed the original invoice's total payable.
    /// [ASSUMPTION A15]: Credited total across all credit notes cannot exceed the original invoice total.
    /// </summary>
    public static bool ValidateCreditNoteAmount(
        decimal originalInvoiceTotal,
        decimal previouslyCreditedTotal,
        decimal newCreditNoteTotal,
        out string? error)
    {
        if (originalInvoiceTotal <= 0m)
        {
            error = "Original invoice total must be greater than zero.";
            return false;
        }

        if (previouslyCreditedTotal < 0m)
        {
            error = "Previously credited total cannot be negative.";
            return false;
        }

        if (newCreditNoteTotal <= 0m)
        {
            error = "Credit note total must be greater than zero.";
            return false;
        }

        var remainingCreditable = originalInvoiceTotal - previouslyCreditedTotal;
        if (newCreditNoteTotal > remainingCreditable)
        {
            error = $"Credit note total ({newCreditNoteTotal:0.000} TND) exceeds the remaining creditable balance ({remainingCreditable:0.000} TND) of the original invoice [ASSUMPTION A15].";
            return false;
        }

        error = null;
        return true;
    }

    // =========================================================================
    // Draft Content Editing (Prohibited once Issued per ADR 0003)
    // =========================================================================

    public void AddLine(InvoiceLine line)
    {
        EnsureDraftState();
        ArgumentNullException.ThrowIfNull(line);
        if (_lines.Count >= MaxLines)
        {
            throw new InvoiceValidationException([$"An invoice cannot contain more than {MaxLines} lines."]);
        }

        _lines.Add(line);
    }

    public void RemoveLine(Guid lineId)
    {
        EnsureDraftState();
        _lines.RemoveAll(l => l.Id == lineId);
    }

    public void SetCustomer(Customer customer)
    {
        EnsureDraftState();
        ArgumentNullException.ThrowIfNull(customer);
        Customer = customer;
    }

    public void SetIssueDate(DateOnly issueDate)
    {
        EnsureDraftState();
        IssueDate = issueDate;
    }

    public void SetSupplierMatriculeFiscal(string supplierMatriculeFiscal)
    {
        EnsureDraftState();
        SupplierMatriculeFiscal = supplierMatriculeFiscal ?? string.Empty;
    }

    public void SetSupplierSnapshot(
        string supplierMatriculeFiscal,
        string? supplierLegalName = null,
        string? supplierAddress = null)
    {
        EnsureDraftState();
        SupplierMatriculeFiscal = supplierMatriculeFiscal ?? string.Empty;
        SupplierLegalName = supplierLegalName;
        SupplierAddress = supplierAddress;
    }

    // =========================================================================
    // Lifecycle Transitions (Draft -> Issued -> Signed -> Submitted -> Registered | Rejected)
    // =========================================================================

    public void Issue(
        InvoiceNumber number,
        DateTimeOffset issuedAt,
        ITaxCalculator taxCalculator,
        IMatriculeFiscalValidator matriculeValidator)
    {
        if (Status != InvoiceStatus.Draft)
        {
            throw new InvalidInvoiceStateTransitionException(Status, nameof(Issue));
        }

        ArgumentNullException.ThrowIfNull(number);
        ArgumentNullException.ThrowIfNull(taxCalculator);
        ArgumentNullException.ThrowIfNull(matriculeValidator);

        var errors = new List<string>();

        // 1. Validate number series matches document kind [ASSUMPTION A17]
        var expectedSeries = NumberingPolicy.GetSeriesCode(Kind);
        if (!string.Equals(number.SeriesCode, expectedSeries, StringComparison.Ordinal))
        {
            errors.Add($"Invoice number series '{number.SeriesCode}' does not match document kind '{Kind}' (expected '{expectedSeries}').");
        }

        // 2. Validate fiscal year equals IssueDate.Year [ASSUMPTION A17 / OPEN question 9]
        if (number.FiscalYear != IssueDate.Year)
        {
            errors.Add($"Invoice number fiscal year ({number.FiscalYear}) does not match issue date year ({IssueDate.Year}) [ASSUMPTION A17 / OPEN question 9].");
        }

        // 3. Validate mandatory legal mentions (Code TVA art. 18 § II)
        ValidateMandatoryMentions(matriculeValidator, errors);

        // 4. Recalculate financial and tax totals via ITaxCalculator contract
        // TaxCalculationException must not escape as a different exception type: wrap so InvoiceValidationException lists all errors
        TaxCalculationResult? taxResult = null;
        if (_lines.Count > 0)
        {
            try
            {
                var taxLines = _lines
                    .Select(l => new TaxCalculationLine(l.Quantity, l.UnitPriceExclTax, l.VatRate))
                    .ToList();

                var taxRequest = new TaxCalculationRequest(taxLines, IssueDate);
                taxResult = taxCalculator.Calculate(taxRequest);
            }
            catch (TaxCalculationException ex)
            {
                errors.Add($"Tax calculation failed: {ex.Message}");
            }
        }

        if (errors.Count > 0)
        {
            throw new InvoiceValidationException(errors);
        }

        Totals = new InvoiceTotals(
            LineResults: taxResult!.LineResults,
            VatSummaries: taxResult.VatSummaries,
            TotalExclTax: taxResult.TotalExclTax,
            TotalVat: taxResult.TotalVat,
            FiscalStamp: taxResult.FiscalStamp,
            TotalPayable: taxResult.TotalPayable);

        Number = number;
        IssuedAt = issuedAt;

        // Compute and seal business content hash (ADR 0003 Step 3)
        ContentHash = ContentHashCalculator.ComputeHash(this);

        Status = InvoiceStatus.Issued;
        _domainEvents.Add(new InvoiceIssued(Id, TenantId, number, issuedAt));
    }

    public void AttachSignedDocument(byte[] bytes, DateTimeOffset at)
    {
        if (_signedDocumentBytes is not null || SignedAt is not null)
        {
            throw new InvalidOperationException("Signed document bytes have already been set and cannot be overwritten (write-once).");
        }

        if (Status != InvoiceStatus.Issued)
        {
            throw new InvalidInvoiceStateTransitionException(Status, nameof(AttachSignedDocument));
        }

        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length == 0)
        {
            throw new ArgumentException("Signed document bytes cannot be empty.", nameof(bytes));
        }

        _signedDocumentBytes = (byte[])bytes.Clone();
        SignedAt = at;
        Status = InvoiceStatus.Signed;
        _domainEvents.Add(new InvoiceSigned(Id, at));
    }

    public void AttachSignedDocument(
        byte[] bytes,
        DateTimeOffset at,
        string signerCertificateThumbprint,
        string signerKind)
    {
        if (SignerCertificateThumbprint is not null || SignerKind is not null)
        {
            throw new InvalidOperationException("Signer identity has already been set and cannot be overwritten (write-once).");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(signerCertificateThumbprint);
        if (signerCertificateThumbprint.Length != 64 || !signerCertificateThumbprint.All(Uri.IsHexDigit))
        {
            throw new ArgumentException("Signer certificate thumbprint must be a 64-character hexadecimal SHA-256 digest.", nameof(signerCertificateThumbprint));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(signerKind);
        if (!string.Equals(signerKind, "Issuer", StringComparison.Ordinal) &&
            !string.Equals(signerKind, "AuthorisedPerson", StringComparison.Ordinal))
        {
            throw new ArgumentException("Signer kind must be 'Issuer' or 'AuthorisedPerson'.", nameof(signerKind));
        }

        AttachSignedDocument(bytes, at);
        SignerCertificateThumbprint = signerCertificateThumbprint.ToUpperInvariant();
        SignerKind = signerKind;
    }

    public void MarkSubmitted(DateTimeOffset at)
    {
        if (Status != InvoiceStatus.Signed)
        {
            throw new InvalidInvoiceStateTransitionException(Status, nameof(MarkSubmitted));
        }

        if (SubmittedAt is not null)
        {
            throw new InvalidOperationException("Submission timestamp has already been set and cannot be overwritten (write-once).");
        }

        SubmittedAt = at;
        Status = InvoiceStatus.Submitted;
        _domainEvents.Add(new InvoiceSubmitted(Id, at));
    }

    public void Register(
        byte[] ttnCounterSignedBytes,
        string ttnReference,
        byte[] sealPayload,
        DateTimeOffset at)
    {
        if (_ttnCounterSignedBytes is not null || _ttnReference is not null || _sealPayload is not null || RegisteredAt is not null)
        {
            throw new InvalidOperationException("TTN countersignature and registration artifacts have already been set and cannot be overwritten (write-once).");
        }

        if (Status != InvoiceStatus.Submitted)
        {
            throw new InvalidInvoiceStateTransitionException(Status, nameof(Register));
        }

        ArgumentNullException.ThrowIfNull(ttnCounterSignedBytes);
        ArgumentException.ThrowIfNullOrWhiteSpace(ttnReference);
        ArgumentNullException.ThrowIfNull(sealPayload);

        if (ttnCounterSignedBytes.Length == 0)
        {
            throw new ArgumentException("TTN countersigned bytes cannot be empty.", nameof(ttnCounterSignedBytes));
        }

        _ttnCounterSignedBytes = (byte[])ttnCounterSignedBytes.Clone();
        _ttnReference = ttnReference;
        _sealPayload = (byte[])sealPayload.Clone();
        RegisteredAt = at;

        Status = InvoiceStatus.Registered;
        _domainEvents.Add(new InvoiceRegistered(Id, ttnReference, at));
    }

    public void Reject(string reason, DateTimeOffset at)
    {
        if (Status != InvoiceStatus.Submitted)
        {
            throw new InvalidInvoiceStateTransitionException(Status, nameof(Reject));
        }

        if (RejectedAt is not null || RejectionReason is not null)
        {
            throw new InvalidOperationException("Rejection reason and timestamp have already been set and cannot be overwritten (write-once).");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(reason);

        RejectionReason = reason;
        RejectedAt = at;
        Status = InvoiceStatus.Rejected; // Terminal state per A09
        _domainEvents.Add(new InvoiceRejected(Id, reason, at));
    }

    public void RegisterWithMockReceipt(
        string registrationReference,
        string documentSha256,
        DateTimeOffset registeredAt,
        string receipt,
        string gatewayKeyId)
    {
        if (TtnRegistrationReference is not null ||
            TtnDocumentSha256 is not null ||
            TtnRegisteredAt is not null ||
            TtnReceipt is not null ||
            TtnGatewayKeyId is not null ||
            RegisteredAt is not null ||
            TtnRejectionCode is not null ||
            RejectedAt is not null)
        {
            throw new InvalidOperationException("Registration or rejection artifacts have already been set and cannot be overwritten (write-once).");
        }

        if (Status != InvoiceStatus.Submitted)
        {
            throw new InvalidInvoiceStateTransitionException(Status, nameof(RegisterWithMockReceipt));
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(registrationReference);
        ArgumentException.ThrowIfNullOrWhiteSpace(documentSha256);
        ArgumentException.ThrowIfNullOrWhiteSpace(receipt);
        ArgumentException.ThrowIfNullOrWhiteSpace(gatewayKeyId);

        if (documentSha256.Length != 64 || !documentSha256.All(Uri.IsHexDigit))
        {
            throw new ArgumentException("Document SHA-256 must be a 64-character hex string.", nameof(documentSha256));
        }

        if (System.Text.Encoding.UTF8.GetByteCount(receipt) > 8192)
        {
            throw new ArgumentException("Mock receipt exceeds maximum 8 KiB storage bound.", nameof(receipt));
        }

        TtnRegistrationReference = registrationReference;
        TtnDocumentSha256 = documentSha256.ToLowerInvariant();
        TtnRegisteredAt = registeredAt;
        TtnReceipt = receipt;
        TtnGatewayKeyId = gatewayKeyId;
        RegisteredAt = registeredAt;

        Status = InvoiceStatus.Registered;
        _domainEvents.Add(new InvoiceRegistered(Id, registrationReference, registeredAt));
    }

    public void RejectWithCode(string rejectionCode, DateTimeOffset at)
    {
        if (Status != InvoiceStatus.Submitted)
        {
            throw new InvalidInvoiceStateTransitionException(Status, nameof(RejectWithCode));
        }

        if (TtnRejectionCode is not null ||
            RejectedAt is not null ||
            RejectionReason is not null ||
            TtnReceipt is not null ||
            TtnRegistrationReference is not null)
        {
            throw new InvalidOperationException("Rejection or registration artifacts have already been set and cannot be overwritten (write-once).");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(rejectionCode);
        if (rejectionCode.Length > 128)
        {
            throw new ArgumentException("Rejection code exceeds 128 characters.", nameof(rejectionCode));
        }

        TtnRejectionCode = rejectionCode;
        RejectionReason = rejectionCode;
        RejectedAt = at;
        Status = InvoiceStatus.Rejected;
        _domainEvents.Add(new InvoiceRejected(Id, rejectionCode, at));
    }

    internal string GetContentHashFormatVersion() => ContentHashCalculator.GetFormatVersion(this);

    public bool VerifyContentHash()
    {
        if (string.IsNullOrEmpty(ContentHash))
        {
            return false;
        }

        var recomputed = ContentHashCalculator.ComputeHash(this);
        return string.Equals(ContentHash, recomputed, StringComparison.Ordinal);
    }

    public void ClearDomainEvents() => _domainEvents.Clear();

    private void EnsureDraftState()
    {
        if (Status != InvoiceStatus.Draft)
        {
            throw new InvalidOperationException(
                $"Cannot modify invoice content in state '{Status}'. After Issue, business content is immutable (ADR 0003).");
        }
    }

    private void ValidateMandatoryMentions(IMatriculeFiscalValidator matriculeValidator, List<string> errors)
    {
        if (IssueDate == default)
        {
            errors.Add("Operation/issue date must be specified.");
        }

        if (string.IsNullOrWhiteSpace(SupplierMatriculeFiscal))
        {
            errors.Add("Supplier tax identification number (Matricule Fiscal) is required.");
        }
        else
        {
            var supplierValidation = matriculeValidator.Validate(SupplierMatriculeFiscal);
            if (!supplierValidation.IsValid)
            {
                errors.Add($"Supplier Matricule Fiscal is invalid: {supplierValidation.Error}");
            }
        }

        if (Customer is null)
        {
            errors.Add("Customer identification and address are required.");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(Customer.Name))
            {
                errors.Add("Customer identification (name/company) is required.");
            }

            if (string.IsNullOrWhiteSpace(Customer.Address))
            {
                errors.Add("Customer address is required.");
            }

            if (!string.IsNullOrWhiteSpace(Customer.MatriculeFiscal))
            {
                var customerValidation = matriculeValidator.Validate(Customer.MatriculeFiscal);
                if (!customerValidation.IsValid)
                {
                    errors.Add($"Customer Matricule Fiscal is invalid: {customerValidation.Error}");
                }
            }
        }

        if (_lines.Count == 0)
        {
            errors.Add("Invoice must contain at least one commercial line item.");
        }
        else if (_lines.Count > MaxLines)
        {
            errors.Add($"An invoice cannot contain more than {MaxLines} lines.");
        }

        for (var i = 0; i < _lines.Count; i++)
        {
            var line = _lines[i];
            if (string.IsNullOrWhiteSpace(line.Description))
            {
                errors.Add($"Line {i + 1}: Designation of goods/services is required.");
            }

            if (line.Quantity <= 0m)
            {
                errors.Add($"Line {i + 1}: Quantity must be greater than zero.");
            }

            if (line.UnitPriceExclTax < 0m)
            {
                errors.Add($"Line {i + 1}: Unit price excluding tax cannot be negative.");
            }
        }
    }
}
