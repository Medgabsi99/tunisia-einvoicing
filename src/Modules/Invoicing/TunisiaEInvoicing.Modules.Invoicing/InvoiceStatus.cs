namespace TunisiaEInvoicing.Modules.Invoicing;

/// <summary>
/// Lifecycle states of an electronic invoice under the El Fatoora / TTN compliance flow.
/// [ASSUMPTION A09]: Draft -> Issued -> Signed -> Submitted -> Registered | Rejected.
/// Registered: Accepted and registered by TTN (decree 2016-1066 art. 6).
/// Rejected: Terminal rejection state requiring manual action (A09).
/// </summary>
internal enum InvoiceStatus
{
    Draft = 1,
    Issued = 2,
    Signed = 3,
    Submitted = 4,
    Registered = 5,
    Rejected = 6
}
