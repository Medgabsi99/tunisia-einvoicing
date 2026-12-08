namespace TunisiaEInvoicing.Invoicing.UnitTests;

using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Taxation.Contracts;
using Xunit;

public sealed class InvoiceValidationTests
{
    private readonly FakeTaxCalculator _taxCalculator = new();

    [Fact]
    public void Issue_MissingAllMandatoryMentions_ReportsAllErrorsSimultaneously()
    {
        // Code TVA art. 18 § II requires mandatory mentions:
        // date, supplier tax id, customer name & address, line designation, price, VAT rate
        var validator = new FakeMatriculeValidator();
        var emptyCustomer = new Customer("", "");
        var invoice = Invoice.CreateDraft(
            tenantId: TenantId.New(),
            issueDate: default, // invalid date
            supplierMatriculeFiscal: "   ", // missing supplier tax id
            customer: emptyCustomer);

        // Add line with invalid fields: empty description, 0 quantity, negative price
        invoice.AddLine(new InvoiceLine(Guid.NewGuid(), "", 0m, -10.000m, 0.19m));

        var ex = Assert.Throws<InvoiceValidationException>(() =>
            invoice.Issue(new InvoiceNumber("FAC", 2026, 1), DateTimeOffset.UtcNow, _taxCalculator, validator));

        // Must report all missing mentions simultaneously
        Assert.True(ex.MissingMentions.Count >= 5);
        Assert.Contains(ex.MissingMentions, m => m.Contains("date", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(ex.MissingMentions, m => m.Contains("Supplier", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(ex.MissingMentions, m => m.Contains("Customer identification", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(ex.MissingMentions, m => m.Contains("Customer address", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(ex.MissingMentions, m => m.Contains("Designation", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(ex.MissingMentions, m => m.Contains("Quantity", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(ex.MissingMentions, m => m.Contains("negative", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Issue_SeriesCodeMismatch_ThrowsInvoiceValidationException()
    {
        var validator = new FakeMatriculeValidator();
        var invoice = Invoice.CreateDraft(
            tenantId: TenantId.New(),
            issueDate: new DateOnly(2026, 1, 1),
            supplierMatriculeFiscal: "1234567/A/A/M/000",
            customer: new Customer("Client", "Address"));

        invoice.AddLine(new InvoiceLine(Guid.NewGuid(), "Line", 1m, 10.000m, 0.19m));

        // DocumentKind.Invoice requires series code "FAC", but "AV" is provided
        var wrongNumber = new InvoiceNumber("AV", 2026, 1);
        var ex = Assert.Throws<InvoiceValidationException>(() =>
            invoice.Issue(wrongNumber, DateTimeOffset.UtcNow, _taxCalculator, validator));

        Assert.Contains(ex.MissingMentions, m => m.Contains("does not match document kind", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Issue_FiscalYearMismatch_ThrowsInvoiceValidationException()
    {
        var validator = new FakeMatriculeValidator();
        var invoice = Invoice.CreateDraft(
            tenantId: TenantId.New(),
            issueDate: new DateOnly(2026, 1, 1), // Year 2026
            supplierMatriculeFiscal: "1234567/A/A/M/000",
            customer: new Customer("Client", "Address"));

        invoice.AddLine(new InvoiceLine(Guid.NewGuid(), "Line", 1m, 10.000m, 0.19m));

        // InvoiceNumber with fiscal year 2027 mismatched with issue date 2026 [ASSUMPTION A17 / OPEN question 9]
        var mismatchedYearNumber = new InvoiceNumber("FAC", 2027, 1);
        var ex = Assert.Throws<InvoiceValidationException>(() =>
            invoice.Issue(mismatchedYearNumber, DateTimeOffset.UtcNow, _taxCalculator, validator));

        Assert.Contains(ex.MissingMentions, m => m.Contains("fiscal year (2027) does not match issue date year (2026)", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Issue_TaxCalculationException_WrappedAndReportedWithValidationErrors()
    {
        // TaxCalculationException (e.g. unknown or expired rate) must not escape as an unhandled exception type
        // It must be wrapped so InvoiceValidationException lists all errors together
        var validator = new FakeMatriculeValidator();
        var throwingTaxCalculator = new ThrowingTaxCalculator(new TaxCalculationException("VatRate 0.250 is unknown or not effective."));

        var invoice = Invoice.CreateDraft(
            tenantId: TenantId.New(),
            issueDate: new DateOnly(2026, 1, 1),
            supplierMatriculeFiscal: "1234567/A/A/M/000",
            customer: new Customer("", "Address")); // Missing customer name!

        invoice.AddLine(new InvoiceLine(Guid.NewGuid(), "Line", 1m, 10.000m, 0.25m));

        var ex = Assert.Throws<InvoiceValidationException>(() =>
            invoice.Issue(new InvoiceNumber("FAC", 2026, 1), DateTimeOffset.UtcNow, throwingTaxCalculator, validator));

        // Both customer name validation error and tax calculation error must be present in the exception
        Assert.Contains(ex.MissingMentions, m => m.Contains("Customer identification", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(ex.MissingMentions, m => m.Contains("Tax calculation failed: VatRate 0.250 is unknown", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void InvoiceLine_QuantityWithMoreThan3Decimals_ThrowsArgumentException()
    {
        // [ASSUMPTION A18]: Scale limited to 3 decimals (millimes)
        var ex = Assert.Throws<ArgumentException>(() =>
            new InvoiceLine(Guid.NewGuid(), "Item", 1.2345m, 10.000m, 0.19m));

        Assert.Contains("Quantity cannot have more than 3 decimal places", ex.Message);
        Assert.Equal("quantity", ex.ParamName);
    }

    [Fact]
    public void InvoiceLine_UnitPriceWithMoreThan3Decimals_ThrowsArgumentException()
    {
        // [ASSUMPTION A18]: Scale limited to 3 decimals (millimes)
        var ex = Assert.Throws<ArgumentException>(() =>
            new InvoiceLine(Guid.NewGuid(), "Item", 1.000m, 10.1234m, 0.19m));

        Assert.Contains("Unit price excluding tax cannot have more than 3 decimal places", ex.Message);
        Assert.Equal("unitPriceExclTax", ex.ParamName);
    }

    [Fact]
    public void Issue_InvalidCustomerMatriculeFiscal_ReportsValidationError()
    {
        var validator = new FakeMatriculeValidator();
        var customerWithInvalidTaxId = new Customer("Client", "Address", "INVALID_TAX_ID");
        var invoice = Invoice.CreateDraft(
            tenantId: TenantId.New(),
            issueDate: new DateOnly(2026, 1, 1),
            supplierMatriculeFiscal: "1234567/A/A/M/000",
            customer: customerWithInvalidTaxId);

        invoice.AddLine(new InvoiceLine(Guid.NewGuid(), "Valid Line", 1m, 10.000m, 0.19m));

        var ex = Assert.Throws<InvoiceValidationException>(() =>
            invoice.Issue(new InvoiceNumber("FAC", 2026, 1), DateTimeOffset.UtcNow, _taxCalculator, validator));

        Assert.Contains(ex.MissingMentions, m => m.Contains("Customer Matricule Fiscal is invalid", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Issue_EmptyLineSet_ThrowsInvoiceValidationException()
    {
        var validator = new FakeMatriculeValidator();
        var invoice = Invoice.CreateDraft(
            tenantId: TenantId.New(),
            issueDate: new DateOnly(2026, 1, 1),
            supplierMatriculeFiscal: "1234567/A/A/M/000",
            customer: new Customer("Client", "Address"));

        var ex = Assert.Throws<InvoiceValidationException>(() =>
            invoice.Issue(new InvoiceNumber("FAC", 2026, 1), DateTimeOffset.UtcNow, _taxCalculator, validator));

        Assert.Contains(ex.MissingMentions, m => m.Contains("at least one commercial line", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void AddLine_ExceedingDomainMaxLines_ThrowsInvoiceValidationException()
    {
        var invoice = Invoice.CreateDraft(
            tenantId: TenantId.New(),
            issueDate: new DateOnly(2026, 1, 1),
            supplierMatriculeFiscal: "1234567/A/A/M/000",
            customer: new Customer("Client", "Address"));

        for (var i = 0; i < Invoice.MaxLines; i++)
        {
            invoice.AddLine(new InvoiceLine(Guid.NewGuid(), $"Line {i + 1}", 1m, 10.000m, 0.19m));
        }

        Assert.Equal(Invoice.MaxLines, invoice.Lines.Count);

        var ex = Assert.Throws<InvoiceValidationException>(() =>
            invoice.AddLine(new InvoiceLine(Guid.NewGuid(), "Line 501", 1m, 10.000m, 0.19m)));

        Assert.Contains(ex.MissingMentions, m => m.Contains("500", StringComparison.Ordinal));
    }

    private sealed class ThrowingTaxCalculator : ITaxCalculator
    {
        private readonly TaxCalculationException _exception;

        public ThrowingTaxCalculator(TaxCalculationException exception) => _exception = exception;

        public TaxCalculationResult Calculate(TaxCalculationRequest request) => throw _exception;
    }
}
