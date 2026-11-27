namespace TunisiaEInvoicing.Api.Security;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;
using TunisiaEInvoicing.Api.Contracts.Invoices;

public enum IdempotencyHeaderStatus
{
    Absent,
    Invalid,
    Valid
}

/// <summary>
/// Parses Idempotency-Key headers and computes canonical SHA-256 request hashes
/// over method, route template, route values, and normalized HTTP request DTOs.
/// </summary>
public static partial class IdempotencyRequestHasher
{
    public const string HeaderName = "Idempotency-Key";
    public const string ReplayedHeaderName = "Idempotent-Replayed";

    public static IdempotencyHeaderStatus TryParseHeader(HttpRequest request, out string? key)
    {
        ArgumentNullException.ThrowIfNull(request);

        key = null;
        if (!request.Headers.TryGetValue(HeaderName, out var rawValues) || rawValues.Count == 0)
        {
            return IdempotencyHeaderStatus.Absent;
        }

        if (rawValues.Count != 1)
        {
            return IdempotencyHeaderStatus.Invalid;
        }

        var candidate = rawValues[0];
        if (string.IsNullOrEmpty(candidate) || !IdempotencyKeyRegex().IsMatch(candidate))
        {
            return IdempotencyHeaderStatus.Invalid;
        }

        key = candidate;
        return IdempotencyHeaderStatus.Valid;
    }

    public static string ComputeCreateInvoiceHash(CreateDraftInvoiceHttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var canonical = new CanonicalCreateDraftPayload(
            Method: "POST",
            RouteTemplate: "/api/v1/invoices",
            RouteId: string.Empty,
            IssueDate: request.IssueDate!.Value,
            Customer: new CanonicalCustomerPayload(
                request.Customer!.Name!.Trim(),
                request.Customer.Address!.Trim(),
                string.IsNullOrWhiteSpace(request.Customer.MatriculeFiscal)
                    ? null
                    : request.Customer.MatriculeFiscal.Trim().ToUpperInvariant()),
            Lines: NormalizeLines(request.Lines!));

        return ComputeSha256Json(canonical);
    }

    public static string ComputeCreateCreditNoteHash(Guid originalInvoiceId, CreateCreditNoteDraftHttpRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        var canonical = new CanonicalCreateCreditNotePayload(
            Method: "POST",
            RouteTemplate: "/api/v1/invoices/{id}/credit-notes",
            RouteId: originalInvoiceId.ToString("D"),
            IssueDate: request.IssueDate!.Value,
            Lines: NormalizeLines(request.Lines!));

        return ComputeSha256Json(canonical);
    }

    private static List<CanonicalLinePayload> NormalizeLines(IReadOnlyList<InvoiceLineRequest> lines)
    {
        return lines.Select(l => new CanonicalLinePayload(
            l.Description!.Trim(),
            NormalizeDecimal(l.Quantity!.Value),
            NormalizeDecimal(l.UnitPriceExclTax!.Value),
            NormalizeDecimal(l.VatRate!.Value))).ToList();
    }

    private static decimal NormalizeDecimal(decimal value) => value / 1.000000000000000000000000000000000m;

    private static string ComputeSha256Json<T>(T value)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(value);
        var hash = SHA256.HashData(bytes);
        return Convert.ToHexStringLower(hash);
    }

    [GeneratedRegex("^[A-Za-z0-9_-]{16,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex IdempotencyKeyRegex();

    private sealed record CanonicalCustomerPayload(string Name, string Address, string? MatriculeFiscal);
    private sealed record CanonicalLinePayload(string Description, decimal Quantity, decimal UnitPriceExclTax, decimal VatRate);
    private sealed record CanonicalCreateDraftPayload(
        string Method,
        string RouteTemplate,
        string RouteId,
        DateOnly IssueDate,
        CanonicalCustomerPayload Customer,
        IReadOnlyList<CanonicalLinePayload> Lines);
    private sealed record CanonicalCreateCreditNotePayload(
        string Method,
        string RouteTemplate,
        string RouteId,
        DateOnly IssueDate,
        IReadOnlyList<CanonicalLinePayload> Lines);
}
