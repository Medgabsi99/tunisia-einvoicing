namespace TunisiaEInvoicing.Modules.Compliance.Teif.Contracts;

using System;
using System.Collections.Generic;

/// <summary>
/// Document kind in the placeholder TEIF anti-corruption model.
/// </summary>
public enum TeifDocumentKind
{
    Invoice = 1,
    CreditNote = 2
}

/// <summary>
/// Immutable supplier identity snapshot carried into placeholder XML.
/// </summary>
public sealed record TeifSupplierModel(
    string MatriculeFiscal,
    string? LegalName,
    string? Address);

/// <summary>
/// Immutable customer identity snapshot carried into placeholder XML.
/// </summary>
public sealed record TeifCustomerModel(
    string Name,
    string Address,
    string? MatriculeFiscal);

/// <summary>
/// Immutable commercial line item in the placeholder XML model.
/// </summary>
public sealed record TeifInvoiceLineModel(
    string Description,
    decimal Quantity,
    decimal UnitPriceExclTax,
    decimal VatRate,
    decimal NetAmount,
    decimal VatAmount);

/// <summary>
/// Immutable VAT rate summary bucket in the placeholder XML model.
/// </summary>
public sealed record TeifVatSummaryModel(
    decimal VatRate,
    decimal TaxableAmount,
    decimal VatAmount);

/// <summary>
/// Immutable invoice totals in TND (three decimal places).
/// </summary>
public sealed record TeifInvoiceTotalsModel(
    decimal TotalExclTax,
    decimal TotalVat,
    decimal FiscalStamp,
    decimal TotalPayable);

/// <summary>
/// Anti-corruption representation of an issued invoice or credit note for placeholder serialization.
/// Explicitly a non-normative placeholder pending official TTN TEIF documentation (ADR 0002, OPEN question 1).
/// Never claim instances serialized from this model are TEIF-compliant.
/// </summary>
public sealed record TeifInvoiceModel(
    string Number,
    TeifDocumentKind Kind,
    DateOnly IssueDate,
    string? OriginalInvoiceNumber,
    string Currency,
    TeifSupplierModel Supplier,
    TeifCustomerModel Customer,
    IReadOnlyList<TeifInvoiceLineModel> Lines,
    IReadOnlyList<TeifVatSummaryModel> VatSummaries,
    TeifInvoiceTotalsModel Totals,
    string ContentHash,
    string ContentHashFormatVersion);

/// <summary>
/// Serializes a <see cref="TeifInvoiceModel"/> to deterministic UTF-8 (no BOM) placeholder XML.
/// NOTE: Emits urn:example:einvoicing:placeholder:v0, NOT an official TEIF schema (OPEN question 1).
/// </summary>
public interface ITeifXmlSerializer
{
    byte[] Serialize(TeifInvoiceModel model);
}
