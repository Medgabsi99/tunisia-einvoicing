namespace TunisiaEInvoicing.Modules.Invoicing;

/// <summary>
/// Domain events emitted during the invoice lifecycle.
/// [ASSUMPTION A09]: Events correspond to lifecycle state transitions.
/// </summary>
internal sealed record InvoiceIssued(
    InvoiceId InvoiceId,
    TenantId TenantId,
    InvoiceNumber Number,
    DateTimeOffset IssuedAt);

internal sealed record InvoiceSigned(
    InvoiceId InvoiceId,
    DateTimeOffset SignedAt);

internal sealed record InvoiceSubmitted(
    InvoiceId InvoiceId,
    DateTimeOffset SubmittedAt);

internal sealed record InvoiceRegistered(
    InvoiceId InvoiceId,
    string TtnReference,
    DateTimeOffset RegisteredAt);

internal sealed record InvoiceRejected(
    InvoiceId InvoiceId,
    string Reason,
    DateTimeOffset RejectedAt);
