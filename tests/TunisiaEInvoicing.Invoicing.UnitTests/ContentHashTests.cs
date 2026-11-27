namespace TunisiaEInvoicing.Invoicing.UnitTests;

using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Taxation.Contracts;
using Xunit;

public sealed class ContentHashTests
{
    private readonly FakeTaxCalculator _taxCalculator = new();
    private readonly FakeMatriculeValidator _matriculeValidator = new();

    [Fact]
    public void ContentHash_GoldenHash_MatchesIndependentlyComputedReference()
    {
        // Hand-crafted golden test scenario independently verified via SHA-256 over canonical string.
        // Independent verification command (PowerShell):
        // $c = @('V1', '36:00000000-0000-0000-0000-000000000001', '15:FAC-2026-000001', '7:Invoice', '10:2026-01-15', '17:1234567/A/A/M/000', '13:Customer SARL', '29:Avenue Habib Bourguiba, Tunis', '17:7654321/B/B/C/001', '0:', '1', '19:Consulting Services', '1.000', '100.000', '0.190', '100.000', '19.000', '1', '0.190', '100.000', '19.000', '100.000', '19.000', '1.000', '120.000') -join "`n"
        // [System.BitConverter]::ToString([System.Security.Cryptography.SHA256]::Create().ComputeHash([System.Text.Encoding]::UTF8.GetBytes($c))).Replace('-', '').ToLowerInvariant()
        const string expectedLiteralCanonicalString =
            "V1\n" +
            "36:00000000-0000-0000-0000-000000000001\n" +
            "15:FAC-2026-000001\n" +
            "7:Invoice\n" +
            "10:2026-01-15\n" +
            "17:1234567/A/A/M/000\n" +
            "13:Customer SARL\n" +
            "29:Avenue Habib Bourguiba, Tunis\n" +
            "17:7654321/B/B/C/001\n" +
            "0:\n" +
            "1\n" +
            "19:Consulting Services\n" +
            "1.000\n" +
            "100.000\n" +
            "0.190\n" +
            "100.000\n" +
            "19.000\n" +
            "1\n" +
            "0.190\n" +
            "100.000\n" +
            "19.000\n" +
            "100.000\n" +
            "19.000\n" +
            "1.000\n" +
            "120.000";

        const string expectedGoldenHash = "c05b49b06f1b9d31b25817c12ffac4120187a1c415a517b69b721239d88688e0";

        var tenantId = new TenantId(Guid.Parse("00000000-0000-0000-0000-000000000001"));
        var invoice = Invoice.CreateDraft(
            tenantId: tenantId,
            issueDate: new DateOnly(2026, 1, 15),
            supplierMatriculeFiscal: "1234567/A/A/M/000",
            customer: new Customer("Customer SARL", "Avenue Habib Bourguiba, Tunis", "7654321/B/B/C/001"));

        invoice.AddLine(new InvoiceLine(Guid.Empty, "Consulting Services", 1.000m, 100.000m, 0.190m));

        var number = new InvoiceNumber("FAC", 2026, 1);
        invoice.Issue(number, new DateTimeOffset(2026, 1, 15, 10, 0, 0, TimeSpan.Zero), _taxCalculator, _matriculeValidator);

        var actualCanonical = ContentHashCalculator.SerializeCanonicalString(invoice);
        Assert.Equal(expectedLiteralCanonicalString, actualCanonical);
        Assert.Equal(expectedGoldenHash, invoice.ContentHash);
        Assert.True(invoice.VerifyContentHash());
    }

    [Fact]
    public void ContentHash_LengthPrefixing_PreventsDelimiterCollisionAcrossAdjacentTextFields()
    {
        // Proves that length-prefixing guarantees ambiguity resistance:
        // Scenario A: Customer Name "X\nY", Address "Z"
        // Scenario B: Customer Name "X", Address "Y\nZ"
        // Without length-prefixing, both produce identical lines "X\nY\nZ".
        // With length prefixing:
        // Scenario A produces "3:X\nY\n1:Z\n"
        // Scenario B produces "1:X\n3:Y\nZ\n"
        var tenantId = TenantId.New();
        var date = new DateOnly(2026, 1, 1);
        var number = new InvoiceNumber("FAC", 2026, 1);

        var invA = Invoice.CreateDraft(tenantId, date, "1234567/A/A/M/000", new Customer("X\nY", "Z"));
        invA.AddLine(new InvoiceLine(Guid.NewGuid(), "Item", 1m, 10.000m, 0.19m));
        invA.Issue(number, DateTimeOffset.UtcNow, _taxCalculator, _matriculeValidator);

        var invB = Invoice.CreateDraft(tenantId, date, "1234567/A/A/M/000", new Customer("X", "Y\nZ"));
        invB.AddLine(new InvoiceLine(Guid.NewGuid(), "Item", 1m, 10.000m, 0.19m));
        invB.Issue(number, DateTimeOffset.UtcNow, _taxCalculator, _matriculeValidator);

        Assert.NotEqual(invA.ContentHash, invB.ContentHash);
    }

    [Fact]
    public void ContentHash_Determinism_SameContentProducesIdenticalHash()
    {
        var tenantId = TenantId.New();
        var number = new InvoiceNumber("FAC", 2026, 42);
        var date = new DateOnly(2026, 3, 1);
        var customer = new Customer("Beta Corp", "Sousse, Tunisia", "1111111/A/A/M/000");

        var inv1 = Invoice.CreateDraft(tenantId, date, "1234567/A/A/M/000", customer);
        inv1.AddLine(new InvoiceLine(Guid.NewGuid(), "Product A", 2m, 50.000m, 0.19m));
        inv1.Issue(number, DateTimeOffset.UtcNow, _taxCalculator, _matriculeValidator);

        var inv2 = Invoice.CreateDraft(tenantId, date, "1234567/A/A/M/000", customer);
        inv2.AddLine(new InvoiceLine(Guid.NewGuid(), "Product A", 2m, 50.000m, 0.19m));
        inv2.Issue(number, DateTimeOffset.UtcNow, _taxCalculator, _matriculeValidator);

        Assert.Equal(inv1.ContentHash, inv2.ContentHash);
    }

    [Fact]
    public void ContentHash_Sensitivity_AlteringAnySingleBusinessFieldChangesHash()
    {
        var tenantId = TenantId.New();
        var number = new InvoiceNumber("FAC", 2026, 1);
        var date = new DateOnly(2026, 1, 1);

        string ComputeBaseHash(
            DateOnly d,
            string customerName,
            decimal quantity,
            decimal unitPrice)
        {
            var inv = Invoice.CreateDraft(tenantId, d, "1234567/A/A/M/000", new Customer(customerName, "Tunis"));
            inv.AddLine(new InvoiceLine(Guid.NewGuid(), "Item", quantity, unitPrice, 0.19m));
            inv.Issue(number, DateTimeOffset.UtcNow, _taxCalculator, _matriculeValidator);
            return inv.ContentHash!;
        }

        var baseHash = ComputeBaseHash(date, "Client A", 1m, 10.000m);

        // 1. Changing date changes hash
        var diffDateHash = ComputeBaseHash(new DateOnly(2026, 1, 2), "Client A", 1m, 10.000m);
        Assert.NotEqual(baseHash, diffDateHash);

        // 2. Changing customer name changes hash
        var diffCustomerHash = ComputeBaseHash(date, "Client B", 1m, 10.000m);
        Assert.NotEqual(baseHash, diffCustomerHash);

        // 3. Changing quantity changes hash
        var diffQtyHash = ComputeBaseHash(date, "Client A", 2m, 10.000m);
        Assert.NotEqual(baseHash, diffQtyHash);

        // 4. Changing unit price changes hash
        var diffPriceHash = ComputeBaseHash(date, "Client A", 1m, 11.000m);
        Assert.NotEqual(baseHash, diffPriceHash);
    }

    [Fact]
    public void ContentHash_SignedAndTtnData_DoesNotAlterHash()
    {
        // ADR 0003: Signed bytes, TTN countersignature, and TTN reference are added outside the Issue transaction
        // and must NOT alter the sealed business content hash.
        var invoice = Invoice.CreateDraft(
            TenantId.New(),
            new DateOnly(2026, 1, 1),
            "1234567/A/A/M/000",
            new Customer("Client", "Tunis"));

        invoice.AddLine(new InvoiceLine(Guid.NewGuid(), "Line", 1m, 10.000m, 0.19m));
        invoice.Issue(new InvoiceNumber("FAC", 2026, 1), DateTimeOffset.UtcNow, _taxCalculator, _matriculeValidator);

        var originalHash = invoice.ContentHash;
        Assert.NotNull(originalHash);

        invoice.AttachSignedDocument("signed-bytes"u8.ToArray(), DateTimeOffset.UtcNow);
        Assert.Equal(originalHash, invoice.ContentHash);
        Assert.True(invoice.VerifyContentHash());

        invoice.MarkSubmitted(DateTimeOffset.UtcNow);
        Assert.Equal(originalHash, invoice.ContentHash);
        Assert.True(invoice.VerifyContentHash());

        invoice.Register("ttn-bytes"u8.ToArray(), "TTN-REF-456", "seal-bytes"u8.ToArray(), DateTimeOffset.UtcNow);
        Assert.Equal(originalHash, invoice.ContentHash);
        Assert.True(invoice.VerifyContentHash());
    }

    [Fact]
    public void ContentHash_SupplierLegalNameAndAddress_WhenPresent_AreBoundIntoHash()
    {
        var tenantId = TenantId.New();
        var number = new InvoiceNumber("FAC", 2026, 7);
        var date = new DateOnly(2026, 5, 10);
        var customer = new Customer("Client SARL", "Tunis", "7654321/B/B/M/000");

        string Compute(string mf, string legalName, string address)
        {
            var inv = Invoice.CreateDraft(tenantId, date, mf, customer, legalName, address);
            inv.AddLine(new InvoiceLine(Guid.NewGuid(), "Service", 1m, 100.000m, 0.19m));
            inv.Issue(number, DateTimeOffset.UtcNow, _taxCalculator, _matriculeValidator);
            Assert.True(inv.VerifyContentHash());
            return inv.ContentHash!;
        }

        var h1 = Compute("1234567/A/A/M/000", "Supplier One SARL", "1 Rue Alpha");
        var h2 = Compute("1234567/A/A/M/000", "Supplier Two SARL", "1 Rue Alpha");
        var h3 = Compute("1234567/A/A/M/000", "Supplier One SARL", "2 Rue Beta");
        var h4 = Compute("9876543/B/B/M/000", "Supplier One SARL", "1 Rue Alpha");

        Assert.NotEqual(h1, h2);
        Assert.NotEqual(h1, h3);
        Assert.NotEqual(h1, h4);
    }
}
