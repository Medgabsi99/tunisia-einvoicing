namespace TunisiaEInvoicing.Modules.Compliance.Teif;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using TunisiaEInvoicing.Modules.Compliance.Teif.Contracts;

/// <summary>
/// Deterministic UTF-8 (no BOM) serializer for the placeholder XML schema (urn:example:einvoicing:placeholder:v0).
/// Strictly NOT TEIF-compliant; emits a simplified internal representation pending official TTN XSD (ADR 0002).
/// </summary>
internal sealed class PlaceholderTeifXmlSerializer : ITeifXmlSerializer
{
    public byte[] Serialize(TeifInvoiceModel model)
    {
        ArgumentNullException.ThrowIfNull(model);
        ValidateModel(model);

        using var ms = new MemoryStream();
        var writerSettings = new XmlWriterSettings
        {
            Encoding = PlaceholderXmlSecurity.Utf8NoBom,
            Indent = false,
            OmitXmlDeclaration = false,
            NewLineHandling = NewLineHandling.Entitize,
            CheckCharacters = true,
            CloseOutput = false
        };

        using (var writer = XmlWriter.Create(ms, writerSettings))
        {
            writer.WriteStartDocument();
            writer.WriteStartElement(PlaceholderXmlSecurity.RootElementName, PlaceholderXmlSecurity.PlaceholderNamespace);

            WriteDocumentHeader(writer, model);
            WriteSupplier(writer, model.Supplier);
            WriteCustomer(writer, model.Customer);
            WriteLines(writer, model.Lines);
            WriteVatSummaries(writer, model.VatSummaries);
            WriteTotals(writer, model.Totals);
            WriteIntegrity(writer, model.ContentHash, model.ContentHashFormatVersion);

            writer.WriteEndElement();
            writer.WriteEndDocument();
            writer.Flush();
        }

        return ms.ToArray();
    }

    /// <summary>
    /// Hardened parse path for placeholder XML (enforces byte cap, depth limit, and prohibits DTDs/entities).
    /// </summary>
    internal static TeifInvoiceModel Deserialize(byte[] xmlBytes)
    {
        ArgumentNullException.ThrowIfNull(xmlBytes);
        if (xmlBytes.Length == 0)
        {
            throw new XmlPayloadSecurityException("xml.empty", "XML payload must not be empty.");
        }

        var doc = PlaceholderXmlSecurity.LoadHardenedXmlDocument(xmlBytes);

        var root = doc.DocumentElement
            ?? throw new InvalidOperationException("Missing XML root element.");

        if (!string.Equals(root.NamespaceURI, PlaceholderXmlSecurity.PlaceholderNamespace, StringComparison.Ordinal) ||
            !string.Equals(root.LocalName, PlaceholderXmlSecurity.RootElementName, StringComparison.Ordinal))
        {
            throw new InvalidOperationException("Unexpected placeholder XML root element or namespace.");
        }

        var header = GetRequiredChild(root, "documentHeader");
        var number = ReadRequiredElement(header, "number");
        var kind = Enum.Parse<TeifDocumentKind>(ReadRequiredElement(header, "kind"), ignoreCase: false);
        var issueDate = DateOnly.ParseExact(ReadRequiredElement(header, "issueDate"), "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var originalNumber = ReadOptionalElement(header, "originalInvoiceNumber");
        var currency = ReadRequiredElement(header, "currency");

        var supplierEl = GetRequiredChild(root, "supplier");
        var supplier = new TeifSupplierModel(
            ReadRequiredElement(supplierEl, "matriculeFiscal"),
            ReadOptionalElement(supplierEl, "legalName"),
            ReadOptionalElement(supplierEl, "address"));

        var customerEl = GetRequiredChild(root, "customer");
        var customer = new TeifCustomerModel(
            ReadRequiredElement(customerEl, "name"),
            ReadRequiredElement(customerEl, "address"),
            ReadOptionalElement(customerEl, "matriculeFiscal"));

        var linesEl = GetRequiredChild(root, "lines");
        var lines = new List<TeifInvoiceLineModel>();
        foreach (XmlElement lineEl in linesEl.ChildNodes.OfType<XmlElement>())
        {
            if (!IsPlaceholderElement(lineEl, "line"))
            {
                throw new InvalidOperationException("Unexpected element inside lines container.");
            }

            lines.Add(new TeifInvoiceLineModel(
                ReadRequiredElement(lineEl, "description"),
                ParseDecimal(ReadRequiredElement(lineEl, "quantity")),
                ParseDecimal(ReadRequiredElement(lineEl, "unitPriceExclTax")),
                ParseDecimal(ReadRequiredElement(lineEl, "vatRate")),
                ParseDecimal(ReadRequiredElement(lineEl, "netAmount")),
                ParseDecimal(ReadRequiredElement(lineEl, "vatAmount"))));
        }

        var summariesEl = GetRequiredChild(root, "vatSummaries");
        var summaries = new List<TeifVatSummaryModel>();
        foreach (XmlElement summaryEl in summariesEl.ChildNodes.OfType<XmlElement>())
        {
            if (!IsPlaceholderElement(summaryEl, "vatSummary"))
            {
                throw new InvalidOperationException("Unexpected element inside vatSummaries container.");
            }

            summaries.Add(new TeifVatSummaryModel(
                ParseDecimal(ReadRequiredElement(summaryEl, "vatRate")),
                ParseDecimal(ReadRequiredElement(summaryEl, "taxableAmount")),
                ParseDecimal(ReadRequiredElement(summaryEl, "vatAmount"))));
        }

        var totalsEl = GetRequiredChild(root, "totals");
        var totals = new TeifInvoiceTotalsModel(
            ParseDecimal(ReadRequiredElement(totalsEl, "totalExclTax")),
            ParseDecimal(ReadRequiredElement(totalsEl, "totalVat")),
            ParseDecimal(ReadRequiredElement(totalsEl, "fiscalStamp")),
            ParseDecimal(ReadRequiredElement(totalsEl, "totalPayable")));

        var integrityEl = GetRequiredChild(root, "integrity");
        var contentHash = ReadRequiredElement(integrityEl, "contentHash");
        var hashVersion = ReadRequiredElement(integrityEl, "contentHashFormatVersion");

        return new TeifInvoiceModel(
            number,
            kind,
            issueDate,
            originalNumber,
            currency,
            supplier,
            customer,
            lines,
            summaries,
            totals,
            contentHash,
            hashVersion);
    }

    private static void ValidateModel(TeifInvoiceModel model)
    {
        PlaceholderXmlSecurity.ValidateSafeText(model.Number, nameof(model.Number), 50, required: true);

        if (!Enum.IsDefined(model.Kind))
        {
            throw new ArgumentOutOfRangeException(nameof(model), "Unsupported document kind.");
        }

        if (model.IssueDate == default)
        {
            throw new ArgumentException("Field 'IssueDate' is required.", nameof(model));
        }

        if (model.Kind == TeifDocumentKind.CreditNote)
        {
            PlaceholderXmlSecurity.ValidateSafeText(model.OriginalInvoiceNumber, nameof(model.OriginalInvoiceNumber), 50, required: true);
        }
        else if (!string.IsNullOrEmpty(model.OriginalInvoiceNumber))
        {
            throw new ArgumentException("Field 'OriginalInvoiceNumber' is only allowed for credit notes.", nameof(model));
        }

        if (!string.Equals(model.Currency, "TND", StringComparison.Ordinal))
        {
            throw new ArgumentException("Field 'Currency' must be 'TND'.", nameof(model));
        }

        ArgumentNullException.ThrowIfNull(model.Supplier);
        PlaceholderXmlSecurity.ValidateSafeText(model.Supplier.MatriculeFiscal, "Supplier.MatriculeFiscal", 20, required: true);
        PlaceholderXmlSecurity.ValidateSafeText(model.Supplier.LegalName, "Supplier.LegalName", 200, required: false);
        PlaceholderXmlSecurity.ValidateSafeText(model.Supplier.Address, "Supplier.Address", 300, required: false);

        ArgumentNullException.ThrowIfNull(model.Customer);
        PlaceholderXmlSecurity.ValidateSafeText(model.Customer.Name, "Customer.Name", 200, required: true);
        PlaceholderXmlSecurity.ValidateSafeText(model.Customer.Address, "Customer.Address", 250, required: true);
        PlaceholderXmlSecurity.ValidateSafeText(model.Customer.MatriculeFiscal, "Customer.MatriculeFiscal", 20, required: false);

        if (model.Lines is null || model.Lines.Count == 0)
        {
            throw new ArgumentException("At least one line item is required.", nameof(model));
        }

        if (model.Lines.Count > 500)
        {
            throw new ArgumentException("Invoice line count exceeds maximum of 500.", nameof(model));
        }

        for (var i = 0; i < model.Lines.Count; i++)
        {
            var line = model.Lines[i];
            ArgumentNullException.ThrowIfNull(line);
            PlaceholderXmlSecurity.ValidateSafeText(line.Description, $"Lines[{i}].Description", 500, required: true);
            if (line.Quantity <= 0m)
            {
                throw new ArgumentException($"Field 'Lines[{i}].Quantity' must be positive.", nameof(model));
            }
            if (line.UnitPriceExclTax < 0m || line.VatRate < 0m || line.NetAmount < 0m || line.VatAmount < 0m)
            {
                throw new ArgumentException($"Field 'Lines[{i}]' contains negative monetary or rate values.", nameof(model));
            }
        }

        if (model.VatSummaries is null || model.VatSummaries.Count == 0)
        {
            throw new ArgumentException("At least one VAT summary entry is required.", nameof(model));
        }

        if (model.VatSummaries.Count > 50)
        {
            throw new ArgumentException("VAT summary count exceeds maximum of 50.", nameof(model));
        }

        for (var i = 0; i < model.VatSummaries.Count; i++)
        {
            var summary = model.VatSummaries[i];
            ArgumentNullException.ThrowIfNull(summary);
            if (summary.VatRate < 0m || summary.TaxableAmount < 0m || summary.VatAmount < 0m)
            {
                throw new ArgumentException($"Field 'VatSummaries[{i}]' contains negative values.", nameof(model));
            }
        }

        ArgumentNullException.ThrowIfNull(model.Totals);
        if (model.Totals.TotalExclTax < 0m || model.Totals.TotalVat < 0m || model.Totals.FiscalStamp < 0m || model.Totals.TotalPayable < 0m)
        {
            throw new ArgumentException("Totals cannot contain negative values.", nameof(model));
        }

        PlaceholderXmlSecurity.ValidateSafeText(model.ContentHash, nameof(model.ContentHash), 64, required: true);
        PlaceholderXmlSecurity.ValidateSafeText(model.ContentHashFormatVersion, nameof(model.ContentHashFormatVersion), 16, required: true);
    }

    private static void WriteDocumentHeader(XmlWriter writer, TeifInvoiceModel model)
    {
        writer.WriteStartElement("documentHeader", PlaceholderXmlSecurity.PlaceholderNamespace);
        writer.WriteElementString("number", PlaceholderXmlSecurity.PlaceholderNamespace, model.Number);
        writer.WriteElementString("kind", PlaceholderXmlSecurity.PlaceholderNamespace, model.Kind.ToString());
        writer.WriteElementString("issueDate", PlaceholderXmlSecurity.PlaceholderNamespace, model.IssueDate.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture));
        if (!string.IsNullOrEmpty(model.OriginalInvoiceNumber))
        {
            writer.WriteElementString("originalInvoiceNumber", PlaceholderXmlSecurity.PlaceholderNamespace, model.OriginalInvoiceNumber);
        }
        writer.WriteElementString("currency", PlaceholderXmlSecurity.PlaceholderNamespace, model.Currency);
        writer.WriteEndElement();
    }

    private static void WriteSupplier(XmlWriter writer, TeifSupplierModel supplier)
    {
        writer.WriteStartElement("supplier", PlaceholderXmlSecurity.PlaceholderNamespace);
        writer.WriteElementString("matriculeFiscal", PlaceholderXmlSecurity.PlaceholderNamespace, supplier.MatriculeFiscal);
        if (!string.IsNullOrWhiteSpace(supplier.LegalName))
        {
            writer.WriteElementString("legalName", PlaceholderXmlSecurity.PlaceholderNamespace, supplier.LegalName);
        }
        if (!string.IsNullOrWhiteSpace(supplier.Address))
        {
            writer.WriteElementString("address", PlaceholderXmlSecurity.PlaceholderNamespace, supplier.Address);
        }
        writer.WriteEndElement();
    }

    private static void WriteCustomer(XmlWriter writer, TeifCustomerModel customer)
    {
        writer.WriteStartElement("customer", PlaceholderXmlSecurity.PlaceholderNamespace);
        writer.WriteElementString("name", PlaceholderXmlSecurity.PlaceholderNamespace, customer.Name);
        writer.WriteElementString("address", PlaceholderXmlSecurity.PlaceholderNamespace, customer.Address);
        if (!string.IsNullOrWhiteSpace(customer.MatriculeFiscal))
        {
            writer.WriteElementString("matriculeFiscal", PlaceholderXmlSecurity.PlaceholderNamespace, customer.MatriculeFiscal);
        }
        writer.WriteEndElement();
    }

    private static void WriteLines(XmlWriter writer, IReadOnlyList<TeifInvoiceLineModel> lines)
    {
        writer.WriteStartElement("lines", PlaceholderXmlSecurity.PlaceholderNamespace);
        foreach (var line in lines)
        {
            writer.WriteStartElement("line", PlaceholderXmlSecurity.PlaceholderNamespace);
            writer.WriteElementString("description", PlaceholderXmlSecurity.PlaceholderNamespace, line.Description);
            writer.WriteElementString("quantity", PlaceholderXmlSecurity.PlaceholderNamespace, FormatDecimal(line.Quantity));
            writer.WriteElementString("unitPriceExclTax", PlaceholderXmlSecurity.PlaceholderNamespace, FormatDecimal(line.UnitPriceExclTax));
            writer.WriteElementString("vatRate", PlaceholderXmlSecurity.PlaceholderNamespace, FormatDecimal(line.VatRate));
            writer.WriteElementString("netAmount", PlaceholderXmlSecurity.PlaceholderNamespace, FormatDecimal(line.NetAmount));
            writer.WriteElementString("vatAmount", PlaceholderXmlSecurity.PlaceholderNamespace, FormatDecimal(line.VatAmount));
            writer.WriteEndElement();
        }
        writer.WriteEndElement();
    }

    private static void WriteVatSummaries(XmlWriter writer, IReadOnlyList<TeifVatSummaryModel> vatSummaries)
    {
        writer.WriteStartElement("vatSummaries", PlaceholderXmlSecurity.PlaceholderNamespace);
        foreach (var summary in vatSummaries.OrderBy(v => v.VatRate))
        {
            writer.WriteStartElement("vatSummary", PlaceholderXmlSecurity.PlaceholderNamespace);
            writer.WriteElementString("vatRate", PlaceholderXmlSecurity.PlaceholderNamespace, FormatDecimal(summary.VatRate));
            writer.WriteElementString("taxableAmount", PlaceholderXmlSecurity.PlaceholderNamespace, FormatDecimal(summary.TaxableAmount));
            writer.WriteElementString("vatAmount", PlaceholderXmlSecurity.PlaceholderNamespace, FormatDecimal(summary.VatAmount));
            writer.WriteEndElement();
        }
        writer.WriteEndElement();
    }

    private static void WriteTotals(XmlWriter writer, TeifInvoiceTotalsModel totals)
    {
        writer.WriteStartElement("totals", PlaceholderXmlSecurity.PlaceholderNamespace);
        writer.WriteElementString("totalExclTax", PlaceholderXmlSecurity.PlaceholderNamespace, FormatDecimal(totals.TotalExclTax));
        writer.WriteElementString("totalVat", PlaceholderXmlSecurity.PlaceholderNamespace, FormatDecimal(totals.TotalVat));
        writer.WriteElementString("fiscalStamp", PlaceholderXmlSecurity.PlaceholderNamespace, FormatDecimal(totals.FiscalStamp));
        writer.WriteElementString("totalPayable", PlaceholderXmlSecurity.PlaceholderNamespace, FormatDecimal(totals.TotalPayable));
        writer.WriteEndElement();
    }

    private static void WriteIntegrity(XmlWriter writer, string contentHash, string contentHashFormatVersion)
    {
        writer.WriteStartElement("integrity", PlaceholderXmlSecurity.PlaceholderNamespace);
        writer.WriteElementString("contentHash", PlaceholderXmlSecurity.PlaceholderNamespace, contentHash);
        writer.WriteElementString("contentHashFormatVersion", PlaceholderXmlSecurity.PlaceholderNamespace, contentHashFormatVersion);
        writer.WriteEndElement();
    }

    private static string FormatDecimal(decimal value)
        => value.ToString("0.000", CultureInfo.InvariantCulture);

    private static decimal ParseDecimal(string value)
        => decimal.Parse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);

    private static bool IsPlaceholderElement(XmlElement element, string localName)
        => string.Equals(element.NamespaceURI, PlaceholderXmlSecurity.PlaceholderNamespace, StringComparison.Ordinal)
           && string.Equals(element.LocalName, localName, StringComparison.Ordinal);

    private static XmlElement GetRequiredChild(XmlElement parent, string localName)
    {
        foreach (XmlNode node in parent.ChildNodes)
        {
            if (node is XmlElement el && IsPlaceholderElement(el, localName))
            {
                return el;
            }
        }

        throw new InvalidOperationException($"Missing required element '{localName}'.");
    }

    private static string ReadRequiredElement(XmlElement parent, string localName)
        => GetRequiredChild(parent, localName).InnerText;

    private static string? ReadOptionalElement(XmlElement parent, string localName)
    {
        foreach (XmlNode node in parent.ChildNodes)
        {
            if (node is XmlElement el && IsPlaceholderElement(el, localName))
            {
                return el.InnerText;
            }
        }

        return null;
    }
}
