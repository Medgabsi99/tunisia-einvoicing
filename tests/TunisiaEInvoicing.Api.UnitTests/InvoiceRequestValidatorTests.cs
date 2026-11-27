namespace TunisiaEInvoicing.Api.UnitTests;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;
using TunisiaEInvoicing.Api.Contracts.Invoices;
using TunisiaEInvoicing.Api.Security;
using TunisiaEInvoicing.Api.Validation;
using Xunit;

public sealed class InvoiceRequestValidatorTests
{
    private static CreateDraftInvoiceHttpRequest ValidCreateRequest() => new(
        new DateOnly(2026, 5, 10),
        new InvoiceCustomerRequest("Acme SARL", "10 Avenue Habib Bourguiba, Tunis", "7654321/B/B/M/000"),
        [new InvoiceLineRequest("Consulting", 2.500m, 120.125m, 0.19m)]);

    [Fact]
    public void ValidateCreateDraft_ValidRequest_ReturnsNoErrors()
    {
        var errors = InvoiceRequestValidator.ValidateCreateDraft(ValidCreateRequest());
        Assert.Empty(errors);
    }

    [Fact]
    public void ValidateCreateDraft_MissingRequiredFields_ReturnsFieldKeyedErrors()
    {
        var req = new CreateDraftInvoiceHttpRequest(null, null, []);
        var errors = InvoiceRequestValidator.ValidateCreateDraft(req);

        Assert.Contains("issueDate", errors.Keys);
        Assert.Contains("customer", errors.Keys);
        Assert.Contains("lines", errors.Keys);
    }

    [Theory]
    [InlineData(1.1234, 10.0, 0.19, "lines[0].quantity")]
    [InlineData(1.0, 10.1234, 0.19, "lines[0].unitPriceExclTax")]
    [InlineData(1.0, 10.0, 0.1912, "lines[0].vatRate")]
    public void ValidateCreateDraft_MoreThanThreeDecimals_IsRejected(
        decimal quantity,
        decimal unitPrice,
        decimal vatRate,
        string expectedKey)
    {
        var req = ValidCreateRequest() with
        {
            Lines = [new InvoiceLineRequest("Item", quantity, unitPrice, vatRate)]
        };

        var errors = InvoiceRequestValidator.ValidateCreateDraft(req);
        Assert.Contains(expectedKey, errors.Keys);
    }

    [Fact]
    public void ValidateCreateDraft_NegativeOrZeroLineValues_AreRejected()
    {
        var req = ValidCreateRequest() with
        {
            Lines = [new InvoiceLineRequest(" ", 0m, -1m, -0.05m)]
        };

        var errors = InvoiceRequestValidator.ValidateCreateDraft(req);
        Assert.Contains("lines[0].description", errors.Keys);
        Assert.Contains("lines[0].quantity", errors.Keys);
        Assert.Contains("lines[0].unitPriceExclTax", errors.Keys);
        Assert.Contains("lines[0].vatRate", errors.Keys);
    }

    [Fact]
    public void ValidateReplaceDraft_FieldLengthLimitsExceeded_AreRejected()
    {
        var req = new ReplaceDraftInvoiceHttpRequest(
            new DateOnly(1999, 12, 31),
            new InvoiceCustomerRequest(new string('N', 201), new string('D', 251), new string('M', 21)),
            [new InvoiceLineRequest(new string('L', 501), 1m, 10m, 0.19m)]);

        var errors = InvoiceRequestValidator.ValidateReplaceDraft(req);
        Assert.Contains("issueDate", errors.Keys);
        Assert.Contains("customer.name", errors.Keys);
        Assert.Contains("customer.address", errors.Keys);
        Assert.Contains("customer.matriculeFiscal", errors.Keys);
        Assert.Contains("lines[0].description", errors.Keys);
    }

    [Fact]
    public void ValidateUpsertTenantProfile_ValidAndInvalidInputs_AreValidated()
    {
        var ok = InvoiceRequestValidator.ValidateUpsertTenantProfile(
            new UpsertTenantProfileHttpRequest("Acme Legal", "1234567/A/A/M/000", "10 Avenue Bourguiba"));
        Assert.Empty(ok);

        var bad = InvoiceRequestValidator.ValidateUpsertTenantProfile(
            new UpsertTenantProfileHttpRequest(new string('A', 201), new string('M', 21), " "));
        Assert.Contains("legalName", bad.Keys);
        Assert.Contains("matriculeFiscal", bad.Keys);
        Assert.Contains("address", bad.Keys);
    }

    [Fact]
    public void ValidateCreateCreditNote_InvalidDateAndLine_AreRejected()
    {
        var req = new CreateCreditNoteDraftHttpRequest(null, null);
        var errors = InvoiceRequestValidator.ValidateCreateCreditNote(req);

        Assert.Contains("issueDate", errors.Keys);
        Assert.Contains("lines", errors.Keys);
    }

    [Fact]
    public void TryParseInvoiceListQuery_PageSizeAbove100_IsRejected()
    {
        var query = new QueryCollection(new Dictionary<string, StringValues>
        {
            ["page"] = "1",
            ["pageSize"] = "101",
            ["tenant_id"] = Guid.NewGuid().ToString()
        });

        var ok = InvoiceRequestValidator.TryParseInvoiceListQuery(query, out var parsed, out var errors);

        Assert.False(ok);
        Assert.Null(parsed);
        Assert.Contains("pageSize", errors.Keys);
    }

    [Fact]
    public void TryParseInvoiceListQuery_InvalidFilters_ReturnsErrors()
    {
        var query = new QueryCollection(new Dictionary<string, StringValues>
        {
            ["page"] = "0",
            ["status"] = "BogusStatus",
            ["kind"] = "BogusKind",
            ["issueDateFrom"] = "2026-06-01",
            ["issueDateTo"] = "2026-05-01"
        });

        var ok = InvoiceRequestValidator.TryParseInvoiceListQuery(query, out _, out var errors);

        Assert.False(ok);
        Assert.Contains("page", errors.Keys);
        Assert.Contains("status", errors.Keys);
        Assert.Contains("kind", errors.Keys);
        Assert.Contains("issueDateFrom", errors.Keys);
    }

    [Fact]
    public void TryParseAuditListQuery_InvalidTimestampAndPageSize_ReturnsErrors()
    {
        var query = new QueryCollection(new Dictionary<string, StringValues>
        {
            ["pageSize"] = "200",
            ["from"] = "not-a-timestamp",
            ["to"] = "2026-05-01T00:00:00Z"
        });

        var ok = InvoiceRequestValidator.TryParseAuditListQuery(query, out _, out var errors);

        Assert.False(ok);
        Assert.Contains("pageSize", errors.Keys);
        Assert.Contains("from", errors.Keys);
    }

    [Fact]
    public void TryParseAuditListQuery_DefaultsAndValidRange_Succeeds()
    {
        var query = new QueryCollection(new Dictionary<string, StringValues>
        {
            ["entityType"] = "Invoice",
            ["from"] = "2026-05-01T00:00:00Z",
            ["to"] = "2026-05-31T23:59:59Z"
        });

        var ok = InvoiceRequestValidator.TryParseAuditListQuery(query, out var parsed, out var errors);

        Assert.True(ok);
        Assert.Empty(errors);
        Assert.NotNull(parsed);
        Assert.Equal(1, parsed.Page);
        Assert.Equal(InvoiceRequestValidator.DefaultPageSize, parsed.PageSize);
    }

    [Theory]
    [InlineData("{\"issueDate\":\"2026-05-10\",\"supplierMatriculeFiscal\":\"1234567/A/A/M/000\",\"customer\":{\"name\":\"A\",\"address\":\"B\"},\"lines\":[{\"description\":\"X\",\"quantity\":1,\"unitPriceExclTax\":10,\"vatRate\":0.19}]}")]
    [InlineData("{\"issueDate\":\"2026-05-10\",\"tenantId\":\"11111111-1111-1111-1111-111111111111\",\"customer\":{\"name\":\"A\",\"address\":\"B\"},\"lines\":[{\"description\":\"X\",\"quantity\":1,\"unitPriceExclTax\":10,\"vatRate\":0.19}]}")]
    [InlineData("{\"issueDate\":\"2026-05-10\",\"status\":\"Issued\",\"customer\":{\"name\":\"A\",\"address\":\"B\"},\"lines\":[{\"description\":\"X\",\"quantity\":1,\"unitPriceExclTax\":10,\"vatRate\":0.19}]}")]
    [InlineData("{\"issueDate\":\"2026-05-10\",\"number\":\"FAC-2026-000001\",\"customer\":{\"name\":\"A\",\"address\":\"B\"},\"lines\":[{\"description\":\"X\",\"quantity\":1,\"unitPriceExclTax\":10,\"vatRate\":0.19}]}")]
    [InlineData("{\"issueDate\":\"2026-05-10\",\"customer\":{\"name\":\"A\",\"address\":\"B\"},\"lines\":[{\"description\":\"X\",\"quantity\":1,\"unitPriceExclTax\":10,\"vatRate\":0.19,\"vatAmount\":99}]}")]
    public async Task StrictJsonBodyParser_UnknownOrForbiddenProperty_Returns400WithUnknownPropertyCode(string json)
    {
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(json));

        var result = await StrictJsonBodyParser.ParseRequiredAsync<CreateDraftInvoiceHttpRequest>(
            context.Request,
            CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(StatusCodes.Status400BadRequest, result.StatusCode);
        Assert.Equal("request.unknown_property", result.ErrorCode);
        Assert.NotNull(result.Errors);
        Assert.DoesNotContain("TunisiaEInvoicing", result.Detail!, StringComparison.Ordinal);
    }

    [Fact]
    public async Task StrictJsonBodyParser_OversizedBody_Returns413PayloadTooLarge()
    {
        var oversized = "{\"padding\":\"" + new string('x', StrictJsonBodyParser.MaxInvoiceRequestBodyBytes + 100) + "\"}";
        var context = new DefaultHttpContext();
        context.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(oversized));

        var result = await StrictJsonBodyParser.ParseRequiredAsync<CreateDraftInvoiceHttpRequest>(
            context.Request,
            CancellationToken.None);

        Assert.False(result.IsSuccess);
        Assert.Equal(StatusCodes.Status413PayloadTooLarge, result.StatusCode);
        Assert.Equal("request.payload_too_large", result.ErrorCode);
    }

    [Fact]
    public void InvoiceEtag_RoundTripsAndRejectsWeakOrWildcard()
    {
        const uint sampleXmin = 4294967291u;
        var etag = InvoiceEtag.Format(sampleXmin);

        Assert.StartsWith("\"", etag, StringComparison.Ordinal);
        Assert.EndsWith("\"", etag, StringComparison.Ordinal);

        var ctxValid = new DefaultHttpContext();
        ctxValid.Request.Headers.IfMatch = etag;
        Assert.Equal(IfMatchStatus.Valid, InvoiceEtag.TryParseIfMatch(ctxValid.Request, out var parsed));
        Assert.Equal(sampleXmin, parsed);

        var ctxMissing = new DefaultHttpContext();
        Assert.Equal(IfMatchStatus.Missing, InvoiceEtag.TryParseIfMatch(ctxMissing.Request, out _));

        var ctxWeak = new DefaultHttpContext();
        ctxWeak.Request.Headers.IfMatch = $"W/{etag}";
        Assert.Equal(IfMatchStatus.InvalidOrWeak, InvoiceEtag.TryParseIfMatch(ctxWeak.Request, out _));

        var ctxWildcard = new DefaultHttpContext();
        ctxWildcard.Request.Headers.IfMatch = "*";
        Assert.Equal(IfMatchStatus.InvalidOrWeak, InvoiceEtag.TryParseIfMatch(ctxWildcard.Request, out _));
    }

    [Theory]
    [InlineData(null, IdempotencyHeaderStatus.Absent)]
    [InlineData("short-15-chars!", IdempotencyHeaderStatus.Invalid)]
    [InlineData("invalid spaces in idempotency key", IdempotencyHeaderStatus.Invalid)]
    [InlineData("bad$character_key_12345", IdempotencyHeaderStatus.Invalid)]
    [InlineData("0123456789abcdef", IdempotencyHeaderStatus.Valid)]
    [InlineData("abc_DEF-0123456789_xyz_9876543210-ABCDEFGHIJKLMNOPQRSTUVWXYZ_123", IdempotencyHeaderStatus.Valid)]
    public void IdempotencyRequestHasher_TryParseHeader_ValidatesLengthAndCharset(
        string? rawHeader,
        IdempotencyHeaderStatus expectedStatus)
    {
        var ctx = new DefaultHttpContext();
        if (rawHeader is not null)
        {
            ctx.Request.Headers[IdempotencyRequestHasher.HeaderName] = rawHeader;
        }

        var status = IdempotencyRequestHasher.TryParseHeader(ctx.Request, out var parsed);
        Assert.Equal(expectedStatus, status);
        if (expectedStatus == IdempotencyHeaderStatus.Valid)
        {
            Assert.Equal(rawHeader, parsed);
        }
        else
        {
            Assert.Null(parsed);
        }
    }

    [Fact]
    public void IdempotencyRequestHasher_CanonicalHash_MatchesEquivalentValuesAndDiffersOnChangeOrRoute()
    {
        var r1 = new CreateDraftInvoiceHttpRequest(
            new DateOnly(2026, 5, 10),
            new InvoiceCustomerRequest(" Acme ", " Tunis ", "7654321/b/b/m/000"),
            [new InvoiceLineRequest(" Consulting ", 2.000m, 100.00m, 0.19m)]);
        var r2 = new CreateDraftInvoiceHttpRequest(
            new DateOnly(2026, 5, 10),
            new InvoiceCustomerRequest("Acme", "Tunis", "7654321/B/B/M/000"),
            [new InvoiceLineRequest("Consulting", 2m, 100m, 0.190m)]);
        var r3 = new CreateDraftInvoiceHttpRequest(
            new DateOnly(2026, 5, 10),
            new InvoiceCustomerRequest("Acme", "Tunis", "7654321/B/B/M/000"),
            [new InvoiceLineRequest("Consulting", 3m, 100m, 0.19m)]);

        var h1 = IdempotencyRequestHasher.ComputeCreateInvoiceHash(r1);
        var h2 = IdempotencyRequestHasher.ComputeCreateInvoiceHash(r2);
        var h3 = IdempotencyRequestHasher.ComputeCreateInvoiceHash(r3);

        Assert.Equal(64, h1.Length);
        Assert.Equal(h1, h2);
        Assert.NotEqual(h1, h3);

        var cnReq = new CreateCreditNoteDraftHttpRequest(
            new DateOnly(2026, 5, 10),
            [new InvoiceLineRequest("Refund", 1m, 50m, 0.19m)]);
        var hCn1 = IdempotencyRequestHasher.ComputeCreateCreditNoteHash(Guid.NewGuid(), cnReq);
        var hCn2 = IdempotencyRequestHasher.ComputeCreateCreditNoteHash(Guid.NewGuid(), cnReq);
        Assert.NotEqual(hCn1, hCn2);
    }
}
