namespace TunisiaEInvoicing.Api.UnitTests;

using System;
using Microsoft.AspNetCore.Http;
using TunisiaEInvoicing.Api.Errors;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Taxation.Contracts;
using Xunit;

public sealed class InvoiceProblemDetailsMapperTests
{
    [Fact]
    public void FromException_InvoiceStateConflict_MapsTo409NotDraft()
    {
        var ex = new InvoiceStateConflictException("Issued", "Issue", "Not draft.");
        var problem = InvoiceProblemDetailsMapper.FromException(ex);

        Assert.Equal(StatusCodes.Status409Conflict, problem.StatusCode);
        Assert.Equal("invoice.not_draft", problem.Code);
    }

    [Fact]
    public void FromException_DraftConcurrency_MapsTo412PreconditionFailed()
    {
        var ex = new DraftConcurrencyException("Stale version");
        var problem = InvoiceProblemDetailsMapper.FromException(ex);

        Assert.Equal(StatusCodes.Status412PreconditionFailed, problem.StatusCode);
        Assert.Equal("invoice.precondition_failed", problem.Code);
    }

    [Fact]
    public void FromException_NumberSequenceOverflow_MapsTo422WithOverflowCode()
    {
        var ex = new NumberSequenceOverflowException("FAC", 2026, 1_000_000, "Sequence overflow.");
        var problem = InvoiceProblemDetailsMapper.FromException(ex);

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, problem.StatusCode);
        Assert.Equal("invoice.number_sequence_overflow", problem.Code);
    }

    [Fact]
    public void FromException_TaxCalculation_MapsTo422TaxCode()
    {
        var ex = new TaxCalculationException("Unknown VAT rate");
        var problem = InvoiceProblemDetailsMapper.FromException(ex);

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, problem.StatusCode);
        Assert.Equal("tax.calculation_failed", problem.Code);
    }

    [Fact]
    public void FromException_InvoiceDomainValidation_MatriculeOnly_MapsTo422InvalidMatricule()
    {
        var ex = new InvoiceDomainValidationException(
            ["Supplier Matricule Fiscal is invalid: bad format."],
            "Validation failed.");

        var problem = InvoiceProblemDetailsMapper.FromException(ex);

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, problem.StatusCode);
        Assert.Equal("invoice.invalid_matricule_fiscal", problem.Code);
        Assert.NotNull(problem.Errors);
        Assert.Contains("supplierMatriculeFiscal", problem.Errors.Keys);
    }

    [Theory]
    [InlineData("Credit note total exceeds the remaining creditable balance of the original invoice.", "credit_note.exceeds_balance")]
    [InlineData("Original invoice 'FAC-2026-000001' is in Draft/Rejected state (current status: Draft).", "credit_note.invalid_original_status")]
    [InlineData("Cannot issue a credit note against another credit note.", "credit_note.original_is_credit_note")]
    [InlineData("Original invoice 'FAC-2026-999999' was not found for tenant.", "credit_note.original_not_found")]
    [InlineData("Credit note customer must match original.", "credit_note.validation_failed")]
    public void FromException_CreditNoteValidation_MapsToSpecific422Codes(string message, string expectedCode)
    {
        var ex = new CreditNoteDomainValidationException(message);
        var problem = InvoiceProblemDetailsMapper.FromException(ex);

        Assert.Equal(StatusCodes.Status422UnprocessableEntity, problem.StatusCode);
        Assert.Equal(expectedCode, problem.Code);
    }

    [Fact]
    public void FromException_UnexpectedInvalidOperationException_MapsTo500WithoutInternalDetails()
    {
        var ex = new InvalidOperationException("Internal SQL constraint failed at line 42");
        var problem = InvoiceProblemDetailsMapper.FromException(ex);

        Assert.Equal(StatusCodes.Status500InternalServerError, problem.StatusCode);
        Assert.Equal("server.internal_error", problem.Code);
        Assert.DoesNotContain("SQL", problem.Detail, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("Invoice not found or does not belong to the current tenant.", StatusCodes.Status404NotFound, "invoice.not_found")]
    [InlineData("Invoice is not in Draft state (current: Issued).", StatusCodes.Status409Conflict, "invoice.not_draft")]
    [InlineData("Invoice was concurrently modified.", StatusCodes.Status409Conflict, "invoice.concurrency_conflict")]
    public void FromIssueResult_CleanFailures_MapToExpectedStatusAndCode(string error, int expectedStatus, string expectedCode)
    {
        var result = new IssueInvoiceResult(false, null, error);
        var problem = InvoiceProblemDetailsMapper.FromIssueResult(result);

        Assert.Equal(expectedStatus, problem.StatusCode);
        Assert.Equal(expectedCode, problem.Code);
    }
}
