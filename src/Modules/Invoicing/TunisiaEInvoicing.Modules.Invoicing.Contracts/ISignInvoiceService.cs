namespace TunisiaEInvoicing.Modules.Invoicing.Contracts;

using System;
using System.Threading;
using System.Threading.Tasks;

/// <summary>
/// Outcome of signing an Issued invoice with the tenant's configured or development signing key.
/// </summary>
public sealed record SignInvoiceResult(
    Guid InvoiceId,
    DateTimeOffset SignedAt,
    string SignerCertificateThumbprint,
    string SignerKind);

/// <summary>
/// Application orchestration service transitioning an invoice from Issued to Signed (ADR 0003, ADR 0007).
/// </summary>
public interface ISignInvoiceService
{
    Task<SignInvoiceResult> SignAsync(Guid invoiceId, CancellationToken cancellationToken = default);
}
