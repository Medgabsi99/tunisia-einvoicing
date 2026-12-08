namespace TunisiaEInvoicing.Modules.Documents;

using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;

internal sealed record MockQrPayload(
    [property: JsonPropertyName("v")] string ProfileVersion,
    [property: JsonPropertyName("mock")] bool IsMock,
    [property: JsonPropertyName("notice")] string Notice,
    [property: JsonPropertyName("number")] string InvoiceNumber,
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("supplierMf")] string SupplierMatriculeFiscal,
    [property: JsonPropertyName("currency")] string Currency,
    [property: JsonPropertyName("totalTtc")] string TotalTtc,
    [property: JsonPropertyName("issueDate")] string IssueDate,
    [property: JsonPropertyName("documentSha256"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DocumentSha256,
    [property: JsonPropertyName("registrationReference"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RegistrationReference);

/// <summary>
/// Builds a clearly labelled MOCK QR payload (mock-v0).
/// Official El Fatoora / TTN visible seal payload &amp; encoding remain unknown (OPEN question 19 / 27).
/// </summary>
internal static class MockQrPayloadBuilder
{
    public const string ProfileVersion = "mock-v0";
    public const string MockNotice = "MOCK payload - not official El Fatoora / TTN QR";

    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        WriteIndented = false
    };

    public static MockQrPayload BuildPayload(InvoicePdfProjectionDto invoice)
    {
        ArgumentNullException.ThrowIfNull(invoice);

        return new MockQrPayload(
            ProfileVersion: ProfileVersion,
            IsMock: true,
            Notice: MockNotice,
            InvoiceNumber: invoice.Number,
            Kind: invoice.Kind,
            SupplierMatriculeFiscal: invoice.SupplierMatriculeFiscal,
            Currency: TunisianNumberFormatter.CurrencyCode,
            TotalTtc: TunisianNumberFormatter.FormatDecimal(invoice.Totals.TotalPayable),
            IssueDate: TunisianNumberFormatter.FormatDate(invoice.IssueDate),
            DocumentSha256: string.IsNullOrWhiteSpace(invoice.DocumentSha256) ? null : invoice.DocumentSha256,
            RegistrationReference: string.IsNullOrWhiteSpace(invoice.RegistrationReference) ? null : invoice.RegistrationReference);
    }

    public static string Serialize(InvoicePdfProjectionDto invoice)
    {
        var payload = BuildPayload(invoice);
        return JsonSerializer.Serialize(payload, SerializerOptions);
    }
}
