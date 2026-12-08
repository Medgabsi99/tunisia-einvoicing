namespace TunisiaEInvoicing.Modules.Documents.Contracts;

using System;
using System.Threading;
using System.Threading.Tasks;

public sealed record GeneratedInvoicePdfDto(
    string InvoiceNumber,
    string FileName,
    byte[] PdfBytes);

/// <summary>
/// Renders informative PDF copies with clearly labelled MOCK QR payloads on demand from persisted data.
/// </summary>
public interface IInvoicePdfService
{
    Task<GeneratedInvoicePdfDto?> GenerateInvoicePdfAsync(
        Guid invoiceId,
        CancellationToken cancellationToken = default);
}
