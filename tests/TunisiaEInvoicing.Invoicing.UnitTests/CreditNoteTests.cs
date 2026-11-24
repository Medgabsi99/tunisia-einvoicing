namespace TunisiaEInvoicing.Invoicing.UnitTests;

using System.Reflection;
using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Taxation.Contracts;
using Xunit;

public sealed class CreditNoteTests
{
    private readonly FakeTaxCalculator _taxCalculator = new();
    private readonly FakeMatriculeValidator _matriculeValidator = new();

    [Fact]
    public void CreditNote_ValidOriginalInvoice_CreatesLinkedCreditNote()
    {
        var tenantId = TenantId.New();
        var originalInvoice = CreateIssuedInvoice(tenantId, new InvoiceNumber("FAC", 2026, 1), _taxCalculator, _matriculeValidator);

        var creditNote = Invoice.CreateCreditNote(
            tenantId: tenantId,
            originalInvoice: originalInvoice,
            issueDate: new DateOnly(2026, 1, 20),
            supplierMatriculeFiscal: "1234567/A/A/M/000",
            customer: originalInvoice.Customer);

        Assert.Equal(DocumentKind.CreditNote, creditNote.Kind);
        Assert.Equal(originalInvoice.Number, creditNote.OriginalInvoiceNumber);
        Assert.Equal(InvoiceStatus.Draft, creditNote.Status);
    }

    [Fact]
    public void CreditNote_DraftOriginalInvoice_ThrowsCreditNoteValidationException()
    {
        var tenantId = TenantId.New();
        var draftInvoice = Invoice.CreateDraft(
            tenantId,
            new DateOnly(2026, 1, 1),
            "1234567/A/A/M/000",
            new Customer("Customer SARL", "Avenue Habib Bourguiba, Tunis", "7654321/B/B/C/001"));

        var ex = Assert.Throws<CreditNoteValidationException>(() =>
            Invoice.CreateCreditNote(tenantId, draftInvoice, new DateOnly(2026, 1, 2), "1234567/A/A/M/000", draftInvoice.Customer));

        Assert.Contains("active issued state", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CreditNote_RejectedOriginalInvoice_ThrowsCreditNoteValidationException()
    {
        // Rejected original must NOT be creditable [ASSUMPTION A15 / OPEN question 5]
        var tenantId = TenantId.New();
        var invoice = CreateIssuedInvoice(tenantId, new InvoiceNumber("FAC", 2026, 1), _taxCalculator, _matriculeValidator);
        invoice.AttachSignedDocument("signed"u8.ToArray(), DateTimeOffset.UtcNow);
        invoice.MarkSubmitted(DateTimeOffset.UtcNow);
        invoice.Reject("Schema failure", DateTimeOffset.UtcNow);

        Assert.Equal(InvoiceStatus.Rejected, invoice.Status);

        var ex = Assert.Throws<CreditNoteValidationException>(() =>
            Invoice.CreateCreditNote(tenantId, invoice, new DateOnly(2026, 1, 20), "1234567/A/A/M/000", invoice.Customer));

        Assert.Contains("Rejected", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("active issued state", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CreditNote_DifferentTenant_ThrowsCreditNoteValidationException()
    {
        var tenant1 = TenantId.New();
        var tenant2 = TenantId.New();
        var originalInvoice = CreateIssuedInvoice(tenant1, new InvoiceNumber("FAC", 2026, 1), _taxCalculator, _matriculeValidator);

        var ex = Assert.Throws<CreditNoteValidationException>(() =>
            Invoice.CreateCreditNote(tenant2, originalInvoice, new DateOnly(2026, 1, 2), "1234567/A/A/M/000", originalInvoice.Customer));

        Assert.Contains("same tenant", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CreditNote_MismatchedSupplierMatriculeFiscal_ThrowsCreditNoteValidationException()
    {
        var tenantId = TenantId.New();
        var originalInvoice = CreateIssuedInvoice(tenantId, new InvoiceNumber("FAC", 2026, 1), _taxCalculator, _matriculeValidator);

        var ex = Assert.Throws<CreditNoteValidationException>(() =>
            Invoice.CreateCreditNote(
                tenantId,
                originalInvoice,
                new DateOnly(2026, 1, 20),
                "9999999/A/A/M/000", // Mismatched supplier
                originalInvoice.Customer));

        Assert.Contains("supplier Matricule Fiscal must match", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CreditNote_MismatchedCustomer_ThrowsCreditNoteValidationException()
    {
        var tenantId = TenantId.New();
        var originalInvoice = CreateIssuedInvoice(tenantId, new InvoiceNumber("FAC", 2026, 1), _taxCalculator, _matriculeValidator);
        var mismatchedCustomer = new Customer("Different Client SARL", "Route de Sousse", "1111111/A/A/M/000");

        var ex = Assert.Throws<CreditNoteValidationException>(() =>
            Invoice.CreateCreditNote(
                tenantId,
                originalInvoice,
                new DateOnly(2026, 1, 20),
                originalInvoice.SupplierMatriculeFiscal,
                mismatchedCustomer));

        Assert.Contains("customer must match", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void CreditNote_OriginalIsCreditNote_ThrowsCreditNoteValidationException()
    {
        var tenantId = TenantId.New();
        var originalInvoice = CreateIssuedInvoice(tenantId, new InvoiceNumber("FAC", 2026, 1), _taxCalculator, _matriculeValidator);

        var firstCreditNote = Invoice.CreateCreditNote(
            tenantId, originalInvoice, new DateOnly(2026, 1, 2), "1234567/A/A/M/000", originalInvoice.Customer);

        firstCreditNote.AddLine(new InvoiceLine(Guid.NewGuid(), "Credit Line", 1m, 10.000m, 0.19m));
        firstCreditNote.Issue(new InvoiceNumber("AV", 2026, 1), DateTimeOffset.UtcNow, _taxCalculator, _matriculeValidator);

        // Attempting to issue a credit note against a credit note must fail
        var ex = Assert.Throws<CreditNoteValidationException>(() =>
            Invoice.CreateCreditNote(tenantId, firstCreditNote, new DateOnly(2026, 1, 3), "1234567/A/A/M/000", originalInvoice.Customer));

        Assert.Contains("Cannot issue a credit note against another credit note", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Invoice_ConstructorsEnforceFactoryRules_NoDirectOrMismatchedCreation()
    {
        // Invoice constructors must be private, preventing invalid DocumentKind and OriginalInvoiceNumber pairings
        var constructors = typeof(Invoice).GetConstructors(BindingFlags.Public | BindingFlags.Instance);
        Assert.Empty(constructors);

        // Draft invoice must have Kind == Invoice and OriginalInvoiceNumber == null
        var draft = Invoice.CreateDraft(
            TenantId.New(),
            new DateOnly(2026, 1, 1),
            "1234567/A/A/M/000",
            new Customer("Customer", "Tunis"));

        Assert.Equal(DocumentKind.Invoice, draft.Kind);
        Assert.Null(draft.OriginalInvoiceNumber);

        // Credit note created via factory has Kind == CreditNote and non-null OriginalInvoiceNumber
        var tenantId = TenantId.New();
        var original = CreateIssuedInvoice(tenantId, new InvoiceNumber("FAC", 2026, 1), _taxCalculator, _matriculeValidator);
        var creditNote = Invoice.CreateCreditNote(
            tenantId,
            original,
            new DateOnly(2026, 1, 20),
            original.SupplierMatriculeFiscal,
            original.Customer);

        Assert.Equal(DocumentKind.CreditNote, creditNote.Kind);
        Assert.NotNull(creditNote.OriginalInvoiceNumber);
        Assert.Equal(original.Number, creditNote.OriginalInvoiceNumber);
    }

    [Theory]
    [InlineData(100.000, 0.000, 50.000, true, null)]
    [InlineData(100.000, 50.000, 50.000, true, null)]
    [InlineData(100.000, 0.000, 100.000, true, null)]
    [InlineData(100.000, 60.000, 50.000, false, "exceeds the remaining creditable balance")]
    [InlineData(100.000, 100.000, 0.001, false, "exceeds the remaining creditable balance")]
    [InlineData(0.000, 0.000, 10.000, false, "Original invoice total must be greater than zero")]
    [InlineData(100.000, -10.000, 50.000, false, "Previously credited total cannot be negative")]
    [InlineData(100.000, 0.000, 0.000, false, "Credit note total must be greater than zero")]
    public void ValidateCreditNoteAmount_ValidatesCumulativeCreditedTotalAgainstOriginal(
        decimal originalTotal,
        decimal previouslyCredited,
        decimal newCreditNoteTotal,
        bool expectedValid,
        string? expectedErrorSubstring)
    {
        var isValid = Invoice.ValidateCreditNoteAmount(
            originalTotal,
            previouslyCredited,
            newCreditNoteTotal,
            out var error);

        Assert.Equal(expectedValid, isValid);
        if (expectedValid)
        {
            Assert.Null(error);
        }
        else
        {
            Assert.NotNull(error);
            Assert.Contains(expectedErrorSubstring!, error, StringComparison.OrdinalIgnoreCase);
        }
    }

    private static Invoice CreateIssuedInvoice(
        TenantId tenantId,
        InvoiceNumber number,
        ITaxCalculator taxCalculator,
        IMatriculeFiscalValidator matriculeValidator)
    {
        var invoice = Invoice.CreateDraft(
            tenantId,
            new DateOnly(2026, 1, 10),
            "1234567/A/A/M/000",
            new Customer("Customer SARL", "Avenue Habib Bourguiba, Tunis", "7654321/B/B/C/001"));

        invoice.AddLine(new InvoiceLine(Guid.NewGuid(), "Consulting", 1m, 100.000m, 0.19m));
        invoice.Issue(number, DateTimeOffset.UtcNow, taxCalculator, matriculeValidator);
        return invoice;
    }
}
