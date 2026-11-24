namespace TunisiaEInvoicing.Invoicing.UnitTests;

using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Taxation.Contracts;
using Xunit;

public sealed class InvoiceLifecycleTests
{
    private readonly FakeTaxCalculator _taxCalculator = new();
    private readonly FakeMatriculeValidator _matriculeValidator = new();

    [Fact]
    public void Lifecycle_FullLegalPath_SucceedsThroughAllStates()
    {
        // Path: Draft -> Issued -> Signed -> Submitted -> Registered
        var invoice = CreateValidDraft();
        var number = new InvoiceNumber("FAC", 2026, 1);
        var now = DateTimeOffset.UtcNow;

        // 1. Issue
        invoice.Issue(number, now, _taxCalculator, _matriculeValidator);
        Assert.Equal(InvoiceStatus.Issued, invoice.Status);
        Assert.Equal(number, invoice.Number);
        Assert.Equal(now, invoice.IssuedAt);
        Assert.NotNull(invoice.ContentHash);

        // 2. AttachSignedDocument
        var signedBytes = "signed-xml-payload"u8.ToArray();
        var signedAt = now.AddMinutes(1);
        invoice.AttachSignedDocument(signedBytes, signedAt);
        Assert.Equal(InvoiceStatus.Signed, invoice.Status);
        Assert.Equal(signedBytes, invoice.SignedDocumentBytes);
        Assert.Equal(signedAt, invoice.SignedAt);

        // 3. MarkSubmitted
        var submittedAt = now.AddMinutes(2);
        invoice.MarkSubmitted(submittedAt);
        Assert.Equal(InvoiceStatus.Submitted, invoice.Status);
        Assert.Equal(submittedAt, invoice.SubmittedAt);

        // 4. Register
        var ttnBytes = "ttn-countersigned-xml"u8.ToArray();
        var sealBytes = "qr-seal-payload"u8.ToArray();
        const string ttnRef = "TTN-2026-REG-987654";
        var registeredAt = now.AddMinutes(3);
        invoice.Register(ttnBytes, ttnRef, sealBytes, registeredAt);

        Assert.Equal(InvoiceStatus.Registered, invoice.Status);
        Assert.Equal(ttnBytes, invoice.TtnCounterSignedBytes);
        Assert.Equal(ttnRef, invoice.TtnReference);
        Assert.Equal(sealBytes, invoice.SealPayload);
        Assert.Equal(registeredAt, invoice.RegisteredAt);
    }

    [Fact]
    public void Lifecycle_SubmittedToRejected_EntersTerminalRejectedStateWithTimestamp()
    {
        var invoice = CreateIssuedInvoice();
        invoice.AttachSignedDocument("signed"u8.ToArray(), DateTimeOffset.UtcNow);
        invoice.MarkSubmitted(DateTimeOffset.UtcNow);

        var rejectedAt = DateTimeOffset.UtcNow;
        invoice.Reject("TTN Schema validation failure: Invalid tax category", rejectedAt);

        Assert.Equal(InvoiceStatus.Rejected, invoice.Status);
        Assert.Equal("TTN Schema validation failure: Invalid tax category", invoice.RejectionReason);
        Assert.Equal(rejectedAt, invoice.RejectedAt);

        // Rejected is terminal (A09): no further transitions permitted
        var exSubmit = Assert.Throws<InvalidInvoiceStateTransitionException>(() =>
            invoice.MarkSubmitted(DateTimeOffset.UtcNow));
        Assert.Equal(InvoiceStatus.Rejected, exSubmit.CurrentStatus);

        var exRegister = Assert.Throws<InvalidInvoiceStateTransitionException>(() =>
            invoice.Register("ttn"u8.ToArray(), "ref", "seal"u8.ToArray(), DateTimeOffset.UtcNow));
        Assert.Equal(InvoiceStatus.Rejected, exRegister.CurrentStatus);
    }

    [Fact]
    public void DraftEditing_AllowedInDraft_ProhibitedAfterIssued()
    {
        var invoice = CreateValidDraft();

        // Editing in Draft succeeds
        invoice.AddLine(new InvoiceLine(Guid.NewGuid(), "Added in draft", 2m, 25.000m, 0.19m));
        Assert.Equal(2, invoice.Lines.Count);

        invoice.SetCustomer(new Customer("Updated Name", "Updated Address"));
        Assert.Equal("Updated Name", invoice.Customer.Name);

        invoice.SetIssueDate(new DateOnly(2026, 1, 20));
        Assert.Equal(new DateOnly(2026, 1, 20), invoice.IssueDate);

        // Issue the invoice
        invoice.Issue(new InvoiceNumber("FAC", 2026, 1), DateTimeOffset.UtcNow, _taxCalculator, _matriculeValidator);

        // Mutators must now throw InvalidOperationException (ADR 0003)
        Assert.Throws<InvalidOperationException>(() =>
            invoice.AddLine(new InvoiceLine(Guid.NewGuid(), "Illegal line", 1m, 10.000m, 0.19m)));

        Assert.Throws<InvalidOperationException>(() =>
            invoice.RemoveLine(invoice.Lines[0].Id));

        Assert.Throws<InvalidOperationException>(() =>
            invoice.SetCustomer(new Customer("Hacked Customer", "Address")));

        Assert.Throws<InvalidOperationException>(() =>
            invoice.SetIssueDate(new DateOnly(2026, 2, 1)));

        Assert.Throws<InvalidOperationException>(() =>
            invoice.SetSupplierMatriculeFiscal("9999999/A/A/M/000"));
    }

    [Fact]
    public void WriteOnceFields_CannotBeOverwritten()
    {
        var invoice = CreateIssuedInvoice();
        var now = DateTimeOffset.UtcNow;
        var signedBytes = "signed-bytes"u8.ToArray();
        invoice.AttachSignedDocument(signedBytes, now);

        Assert.Equal(signedBytes, invoice.SignedDocumentBytes);
        Assert.Equal(now, invoice.SignedAt);

        // Second attempt to set signed bytes must throw
        var exSign = Assert.Throws<InvalidOperationException>(() =>
            invoice.AttachSignedDocument("new-signed-bytes"u8.ToArray(), now.AddMinutes(1)));
        Assert.Contains("write-once", exSign.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(signedBytes, invoice.SignedDocumentBytes);
        Assert.Equal(now, invoice.SignedAt);

        var submittedTime = now.AddMinutes(2);
        invoice.MarkSubmitted(submittedTime);
        Assert.Equal(submittedTime, invoice.SubmittedAt);

        var regTime = now.AddMinutes(3);
        invoice.Register("ttn"u8.ToArray(), "TTN-REF-1", "seal"u8.ToArray(), regTime);
        Assert.Equal(regTime, invoice.RegisteredAt);

        // Second attempt to register must throw
        var exReg = Assert.Throws<InvalidOperationException>(() =>
            invoice.Register("new-ttn"u8.ToArray(), "TTN-REF-2", "new-seal"u8.ToArray(), regTime.AddMinutes(1)));
        Assert.Contains("write-once", exReg.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("TTN-REF-1", invoice.TtnReference);
        Assert.Equal(regTime, invoice.RegisteredAt);
    }

    [Fact]
    public void DomainEvents_EmittedForStateTransitions()
    {
        var invoice = CreateValidDraft();
        var now = DateTimeOffset.UtcNow;

        invoice.Issue(new InvoiceNumber("FAC", 2026, 1), now, _taxCalculator, _matriculeValidator);
        invoice.AttachSignedDocument("signed"u8.ToArray(), now.AddMinutes(1));
        invoice.MarkSubmitted(now.AddMinutes(2));
        invoice.Register("ttn"u8.ToArray(), "TTN-123", "seal"u8.ToArray(), now.AddMinutes(3));

        Assert.Equal(4, invoice.DomainEvents.Count);
        Assert.IsType<InvoiceIssued>(invoice.DomainEvents[0]);
        Assert.IsType<InvoiceSigned>(invoice.DomainEvents[1]);
        Assert.IsType<InvoiceSubmitted>(invoice.DomainEvents[2]);
        Assert.IsType<InvoiceRegistered>(invoice.DomainEvents[3]);

        invoice.ClearDomainEvents();
        Assert.Empty(invoice.DomainEvents);
    }

    [Theory]
    [InlineData("Draft", "AttachSignedDocument")]
    [InlineData("Draft", "MarkSubmitted")]
    [InlineData("Draft", "Register")]
    [InlineData("Draft", "Reject")]
    [InlineData("Issued", "Issue")]
    [InlineData("Issued", "MarkSubmitted")]
    [InlineData("Issued", "Register")]
    [InlineData("Issued", "Reject")]
    [InlineData("Signed", "Issue")]
    [InlineData("Signed", "Register")]
    [InlineData("Signed", "Reject")]
    [InlineData("Submitted", "Issue")]
    [InlineData("Submitted", "MarkSubmitted")]
    [InlineData("Registered", "Issue")]
    [InlineData("Registered", "MarkSubmitted")]
    [InlineData("Registered", "Reject")]
    public void IllegalTransitions_ThrowInvalidInvoiceStateTransitionException(string statusName, string attemptedAction)
    {
        var status = Enum.Parse<InvoiceStatus>(statusName);
        var invoice = CreateInvoiceInStatus(status);

        switch (attemptedAction)
        {
            case "Issue":
                Assert.Throws<InvalidInvoiceStateTransitionException>(() =>
                    invoice.Issue(new InvoiceNumber("FAC", 2026, 1), DateTimeOffset.UtcNow, _taxCalculator, _matriculeValidator));
                break;
            case "AttachSignedDocument":
                Assert.Throws<InvalidInvoiceStateTransitionException>(() =>
                    invoice.AttachSignedDocument("bytes"u8.ToArray(), DateTimeOffset.UtcNow));
                break;
            case "MarkSubmitted":
                Assert.Throws<InvalidInvoiceStateTransitionException>(() =>
                    invoice.MarkSubmitted(DateTimeOffset.UtcNow));
                break;
            case "Register":
                Assert.Throws<InvalidInvoiceStateTransitionException>(() =>
                    invoice.Register("ttn"u8.ToArray(), "ref", "seal"u8.ToArray(), DateTimeOffset.UtcNow));
                break;
            case "Reject":
                Assert.Throws<InvalidInvoiceStateTransitionException>(() =>
                    invoice.Reject("reason", DateTimeOffset.UtcNow));
                break;
        }
    }

    private static Invoice CreateValidDraft()
    {
        var invoice = Invoice.CreateDraft(
            tenantId: TenantId.New(),
            issueDate: new DateOnly(2026, 1, 15),
            supplierMatriculeFiscal: "1234567/A/A/M/000",
            customer: new Customer("Customer SARL", "Avenue Habib Bourguiba, Tunis", "7654321/B/B/C/001"));

        invoice.AddLine(new InvoiceLine(Guid.NewGuid(), "IT Consulting", 1m, 100.000m, 0.19m));
        return invoice;
    }

    private Invoice CreateIssuedInvoice()
    {
        var draft = CreateValidDraft();
        draft.Issue(new InvoiceNumber("FAC", 2026, 1), DateTimeOffset.UtcNow, _taxCalculator, _matriculeValidator);
        return draft;
    }

    private Invoice CreateInvoiceInStatus(InvoiceStatus targetStatus)
    {
        var invoice = CreateValidDraft();
        if (targetStatus == InvoiceStatus.Draft) return invoice;

        invoice.Issue(new InvoiceNumber("FAC", 2026, 1), DateTimeOffset.UtcNow, _taxCalculator, _matriculeValidator);
        if (targetStatus == InvoiceStatus.Issued) return invoice;

        invoice.AttachSignedDocument("signed"u8.ToArray(), DateTimeOffset.UtcNow);
        if (targetStatus == InvoiceStatus.Signed) return invoice;

        invoice.MarkSubmitted(DateTimeOffset.UtcNow);
        if (targetStatus == InvoiceStatus.Submitted) return invoice;

        if (targetStatus == InvoiceStatus.Registered)
        {
            invoice.Register("ttn"u8.ToArray(), "ref", "seal"u8.ToArray(), DateTimeOffset.UtcNow);
            return invoice;
        }

        if (targetStatus == InvoiceStatus.Rejected)
        {
            invoice.Reject("reason", DateTimeOffset.UtcNow);
            return invoice;
        }

        throw new ArgumentOutOfRangeException(nameof(targetStatus));
    }
}
