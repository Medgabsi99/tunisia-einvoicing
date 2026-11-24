namespace TunisiaEInvoicing.Modules.Invoicing.Contracts;

public sealed record IssueInvoiceCommand(
    Guid TenantId,
    Guid InvoiceId);

public sealed record IssueInvoiceResult(
    bool IsSuccess,
    string? InvoiceNumber,
    string? Error);

/// <summary>
/// Application service contract for executing atomic invoice issuance (ADR 0001 / ADR 0003).
/// </summary>
public interface IIssueInvoiceService
{
    Task<IssueInvoiceResult> IssueInvoiceAsync(IssueInvoiceCommand command, CancellationToken cancellationToken = default);
}
