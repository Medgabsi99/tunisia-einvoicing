namespace TunisiaEInvoicing.Modules.Documents;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;
using TunisiaEInvoicing.Modules.Documents.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;

internal static class QuestPdfInvoiceDocumentRenderer
{
    public const string FrenchMockNotice = "Document informatif – non validé par TTN / MOCK";
    public const string EnglishMockNotice = "Informative document – not validated by TTN / MOCK";

    static QuestPdfInvoiceDocumentRenderer()
    {
        QuestPDF.Settings.License = LicenseType.Community;
        QuestPDF.Settings.EnableDebugging = false;
    }

    // QuestPDF GeneratePdf() is synchronous and does not observe CancellationToken once started.
    public static byte[] Render(
        InvoicePdfProjectionDto invoice,
        byte[] qrPngBytes,
        DocumentsOptions options)
    {
        ArgumentNullException.ThrowIfNull(invoice);
        ArgumentNullException.ThrowIfNull(qrPngBytes);
        ArgumentNullException.ThrowIfNull(options);

        if (invoice.Lines.Count > options.MaxLines)
        {
            throw new InvoicePdfLineLimitExceededException(options.MaxLines);
        }

        var kindLabel = string.Equals(invoice.Kind, "CreditNote", StringComparison.OrdinalIgnoreCase)
            ? "AVOIR / CREDIT NOTE"
            : "FACTURE / INVOICE";

        var number = SanitizeText(invoice.Number, 64);
        var originalNumber = string.IsNullOrWhiteSpace(invoice.OriginalInvoiceNumber)
            ? null
            : SanitizeText(invoice.OriginalInvoiceNumber, 64);

        var supplierName = string.IsNullOrWhiteSpace(invoice.SupplierLegalName)
            ? "Non renseigné / Not provided"
            : SanitizeText(invoice.SupplierLegalName, options.MaxPartyTextLength);
        var supplierMf = SanitizeText(invoice.SupplierMatriculeFiscal, 64);
        var supplierAddress = string.IsNullOrWhiteSpace(invoice.SupplierAddress)
            ? "Non renseignée / Not provided"
            : SanitizeText(invoice.SupplierAddress, options.MaxPartyTextLength);

        var customerName = SanitizeText(invoice.Customer.Name, options.MaxPartyTextLength);
        var customerMf = string.IsNullOrWhiteSpace(invoice.Customer.MatriculeFiscal)
            ? "Non renseigné / N/A"
            : SanitizeText(invoice.Customer.MatriculeFiscal, 64);
        var customerAddress = SanitizeText(invoice.Customer.Address, options.MaxPartyTextLength);

        var orderedVatSummaries = invoice.Totals.VatSummaries
            .OrderBy(v => v.VatRate)
            .ToList();

        var sanitizedLines = invoice.Lines
            .Select((line, idx) => new RenderedLine(
                Index: idx + 1,
                Description: SanitizeText(line.Description, options.MaxLineDescriptionLength),
                Quantity: TunisianNumberFormatter.FormatDecimal(line.Quantity),
                UnitPriceExclTax: TunisianNumberFormatter.FormatDecimal(line.UnitPriceExclTax),
                VatRate: TunisianNumberFormatter.FormatVatRate(line.VatRate),
                NetAmount: TunisianNumberFormatter.FormatDecimal(line.NetAmount),
                VatAmount: TunisianNumberFormatter.FormatDecimal(line.VatAmount)))
            .ToList();

        var deterministicTimestamp = invoice.IssuedAt?.UtcDateTime
            ?? invoice.IssueDate.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);

        var document = Document.Create(container =>
        {
            container.Page(page =>
            {
                page.Size(PageSizes.A4);
                page.Margin(1.4f, Unit.Centimetre);
                page.PageColor(Colors.White);
                page.DefaultTextStyle(style => style
                    .FontFamily("Lato")
                    .FontSize(9.5f)
                    .FontColor(Colors.Grey.Darken4)
                    .DisableFontFeature("liga")
                    .DisableFontFeature("clig")
                    .DisableFontFeature("dlig")
                    .DisableFontFeature("calt")
                    .DisableFontFeature("rlig"));

                page.Header().Column(header =>
                {
                    header.Spacing(6);

                    header.Item()
                        .Background(Colors.Amber.Lighten4)
                        .Border(1)
                        .BorderColor(Colors.Amber.Darken2)
                        .PaddingVertical(6)
                        .PaddingHorizontal(10)
                        .Column(notice =>
                        {
                            notice.Item().Text(FrenchMockNotice)
                                .Bold()
                                .FontSize(10)
                                .FontColor(Colors.Red.Darken3);
                            notice.Item().Text(EnglishMockNotice)
                                .FontSize(8.5f)
                                .FontColor(Colors.Grey.Darken3);
                        });

                    header.Item().Row(row =>
                    {
                        row.RelativeItem().Column(left =>
                        {
                            left.Item().Text(kindLabel)
                                .Bold()
                                .FontSize(15)
                                .FontColor(Colors.Blue.Darken3);
                            left.Item().Text($"N° / No: {number}")
                                .SemiBold()
                                .FontSize(11);
                            if (originalNumber is not null)
                            {
                                left.Item().Text($"Facture d'origine / Original invoice: {originalNumber}")
                                    .FontSize(9)
                                    .FontColor(Colors.Grey.Darken2);
                            }
                        });

                        row.ConstantItem(220).AlignRight().Column(right =>
                        {
                            right.Item().AlignRight().Text($"Statut / Status: {invoice.Status}")
                                .SemiBold()
                                .FontSize(10);
                            right.Item().AlignRight().Text($"Date d'émission / Issue date: {TunisianNumberFormatter.FormatDate(invoice.IssueDate)}")
                                .FontSize(8.5f);
                        });
                    });

                    header.Item().LineHorizontal(1).LineColor(Colors.Grey.Lighten2);
                });

                page.Content().PaddingVertical(10).Column(content =>
                {
                    content.Spacing(10);

                    // Parties (Supplier snapshot + Customer)
                    content.Item().Row(row =>
                    {
                        row.Spacing(12);

                        row.RelativeItem()
                            .Border(1)
                            .BorderColor(Colors.Grey.Lighten2)
                            .Background(Colors.Grey.Lighten5)
                            .Padding(8)
                            .Column(supplier =>
                            {
                                supplier.Spacing(2);
                                supplier.Item().Text("ÉMETTEUR / SUPPLIER").Bold().FontSize(9).FontColor(Colors.Blue.Darken3);
                                supplier.Item().Text(supplierName).SemiBold();
                                supplier.Item().Text($"MF / Tax ID: {supplierMf}");
                                supplier.Item().Text($"Adresse / Address: {supplierAddress}").FontSize(8.5f);
                            });

                        row.RelativeItem()
                            .Border(1)
                            .BorderColor(Colors.Grey.Lighten2)
                            .Background(Colors.Grey.Lighten5)
                            .Padding(8)
                            .Column(customer =>
                            {
                                customer.Spacing(2);
                                customer.Item().Text("CLIENT / CUSTOMER").Bold().FontSize(9).FontColor(Colors.Blue.Darken3);
                                customer.Item().Text(customerName).SemiBold();
                                customer.Item().Text($"MF / Tax ID: {customerMf}");
                                customer.Item().Text($"Adresse / Address: {customerAddress}").FontSize(8.5f);
                            });
                    });

                    // Lifecycle timestamps & signing/registration references
                    content.Item()
                        .Border(1)
                        .BorderColor(Colors.Grey.Lighten2)
                        .Padding(8)
                        .Column(meta =>
                        {
                            meta.Spacing(3);
                            meta.Item().Text("RÉFÉRENCES & TRAÇABILITÉ / REFERENCES & LIFECYCLE")
                                .Bold()
                                .FontSize(8.5f)
                                .FontColor(Colors.Blue.Darken3);

                            meta.Item().Row(r =>
                            {
                                r.RelativeItem().Text($"Émise / Issued: {TunisianNumberFormatter.FormatTimestamp(invoice.IssuedAt)}").FontSize(8.2f);
                                r.RelativeItem().Text($"Signée / Signed: {TunisianNumberFormatter.FormatTimestamp(invoice.SignedAt)}").FontSize(8.2f);
                            });

                            meta.Item().Row(r =>
                            {
                                r.RelativeItem().Text($"Soumise / Submitted: {TunisianNumberFormatter.FormatTimestamp(invoice.SubmittedAt)}").FontSize(8.2f);
                                r.RelativeItem().Text($"Enregistrée / Registered: {TunisianNumberFormatter.FormatTimestamp(invoice.RegisteredAt)}").FontSize(8.2f);
                            });

                            if (!string.IsNullOrWhiteSpace(invoice.DocumentSha256))
                            {
                                meta.Item().Text($"SHA-256 document / Document SHA-256: {SanitizeText(invoice.DocumentSha256, 80)}")
                                    .FontSize(8f)
                                    .FontColor(Colors.Grey.Darken2);
                            }

                            if (!string.IsNullOrWhiteSpace(invoice.RegistrationReference))
                            {
                                meta.Item().Text($"Référence MOCK TTN / MOCK Registration Ref: {SanitizeText(invoice.RegistrationReference, 64)}")
                                    .SemiBold()
                                    .FontSize(8.5f)
                                    .FontColor(Colors.Green.Darken3);
                            }

                            if (!string.IsNullOrWhiteSpace(invoice.RejectionCode))
                            {
                                meta.Item().Text($"Code rejet / Rejection Code: {SanitizeText(invoice.RejectionCode, 64)} ({TunisianNumberFormatter.FormatTimestamp(invoice.RejectedAt)})")
                                    .SemiBold()
                                    .FontSize(8.5f)
                                    .FontColor(Colors.Red.Darken2);
                            }
                        });

                    // Invoice lines table (automatically paginates with repeating header)
                    content.Item().Table(table =>
                    {
                        table.ColumnsDefinition(columns =>
                        {
                            columns.ConstantColumn(24);
                            columns.RelativeColumn(1);
                            columns.ConstantColumn(58);
                            columns.ConstantColumn(72);
                            columns.ConstantColumn(46);
                            columns.ConstantColumn(76);
                            columns.ConstantColumn(66);
                        });

                        table.Header(header =>
                        {
                            header.Cell().Element(HeaderCellStyle).Text("#").FontSize(8.2f).SemiBold();
                            header.Cell().Element(HeaderCellStyle).Text("Désignation / Description").FontSize(8.2f).SemiBold();
                            header.Cell().Element(HeaderCellStyle).AlignRight().Text("Qté").FontSize(8.2f).SemiBold();
                            header.Cell().Element(HeaderCellStyle).AlignRight().Text("PU HT").FontSize(8.2f).SemiBold();
                            header.Cell().Element(HeaderCellStyle).AlignRight().Text("TVA").FontSize(8.2f).SemiBold();
                            header.Cell().Element(HeaderCellStyle).AlignRight().Text("Net HT").FontSize(8.2f).SemiBold();
                            header.Cell().Element(HeaderCellStyle).AlignRight().Text("TVA (TND)").FontSize(8.2f).SemiBold();
                        });

                        foreach (var line in sanitizedLines)
                        {
                            table.Cell().Element(BodyCellStyle).Text(line.Index.ToString(CultureInfo.InvariantCulture)).FontSize(8.5f);
                            table.Cell().Element(BodyCellStyle).Text(line.Description).FontSize(8.5f);
                            table.Cell().Element(BodyCellStyle).AlignRight().Text(line.Quantity).FontSize(8.5f);
                            table.Cell().Element(BodyCellStyle).AlignRight().Text(line.UnitPriceExclTax).FontSize(8.5f);
                            table.Cell().Element(BodyCellStyle).AlignRight().Text(line.VatRate).FontSize(8.5f);
                            table.Cell().Element(BodyCellStyle).AlignRight().Text(line.NetAmount).FontSize(8.5f);
                            table.Cell().Element(BodyCellStyle).AlignRight().Text(line.VatAmount).FontSize(8.5f);
                        }
                    });

                    // Bottom section: VAT breakdown + totals on the left, MOCK QR on the right
                    content.Item().ShowEntire().Row(bottom =>
                    {
                        bottom.Spacing(14);

                        bottom.RelativeItem(3).Column(totalsCol =>
                        {
                            totalsCol.Spacing(8);

                            totalsCol.Item().Table(vatTable =>
                            {
                                vatTable.ColumnsDefinition(cols =>
                                {
                                    cols.RelativeColumn();
                                    cols.ConstantColumn(105);
                                    cols.ConstantColumn(110);
                                });

                                vatTable.Header(h =>
                                {
                                    h.Cell().Element(HeaderCellStyle).Text("Taux TVA").FontSize(8.2f).SemiBold();
                                    h.Cell().Element(HeaderCellStyle).AlignRight().Text("Base HT (TND)").FontSize(8.2f).SemiBold();
                                    h.Cell().Element(HeaderCellStyle).AlignRight().Text("Montant TVA (TND)").FontSize(8.2f).SemiBold();
                                });

                                foreach (var vat in orderedVatSummaries)
                                {
                                    vatTable.Cell().Element(BodyCellStyle).Text(TunisianNumberFormatter.FormatVatRate(vat.VatRate)).FontSize(8.5f);
                                    vatTable.Cell().Element(BodyCellStyle).AlignRight().Text(TunisianNumberFormatter.FormatDecimal(vat.TaxableAmount)).FontSize(8.5f);
                                    vatTable.Cell().Element(BodyCellStyle).AlignRight().Text(TunisianNumberFormatter.FormatDecimal(vat.VatAmount)).FontSize(8.5f);
                                }
                            });

                            totalsCol.Item()
                                .Border(1)
                                .BorderColor(Colors.Grey.Lighten1)
                                .Background(Colors.Grey.Lighten5)
                                .Padding(8)
                                .Column(summary =>
                                {
                                    summary.Spacing(3);
                                    RenderTotalRow(summary, "Total HT / Total Excl. Tax", TunisianNumberFormatter.FormatMoney(invoice.Totals.TotalExclTax), bold: false);
                                    RenderTotalRow(summary, "Total TVA / Total VAT", TunisianNumberFormatter.FormatMoney(invoice.Totals.TotalVat), bold: false);
                                    RenderTotalRow(summary, "Timbre fiscal / Fiscal Stamp", TunisianNumberFormatter.FormatMoney(invoice.Totals.FiscalStamp), bold: false);
                                    summary.Item().PaddingVertical(2).LineHorizontal(1).LineColor(Colors.Grey.Medium);
                                    RenderTotalRow(summary, "Total TTC / Total Payable", TunisianNumberFormatter.FormatMoney(invoice.Totals.TotalPayable), bold: true);
                                });
                        });

                        bottom.ConstantItem(155)
                            .Border(1)
                            .BorderColor(Colors.Grey.Lighten2)
                            .Padding(8)
                            .AlignCenter()
                            .Column(qrCol =>
                            {
                                qrCol.Spacing(4);
                                qrCol.Item().AlignCenter().Text("QR MOCK (mock-v0)")
                                    .Bold()
                                    .FontSize(8.5f)
                                    .FontColor(Colors.Red.Darken2);
                                qrCol.Item().AlignCenter().Width(118).Height(118).Image(qrPngBytes);
                                qrCol.Item().AlignCenter().Text("Cachet visuel simulé / Simulated MOCK QR — non validé par TTN")
                                    .FontSize(7.5f)
                                    .FontColor(Colors.Grey.Darken2);
                            });
                    });
                });

                page.Footer().Column(footer =>
                {
                    footer.Spacing(2);
                    footer.Item().LineHorizontal(0.5f).LineColor(Colors.Grey.Lighten2);
                    footer.Item().Row(row =>
                    {
                        row.RelativeItem().Text($"{FrenchMockNotice} | {EnglishMockNotice}")
                            .FontSize(7.5f)
                            .FontColor(Colors.Grey.Darken2);
                        row.ConstantItem(85).AlignRight().Text(text =>
                        {
                            text.DefaultTextStyle(s => s.FontSize(7.5f).FontColor(Colors.Grey.Darken2));
                            text.Span("Page ");
                            text.CurrentPageNumber();
                            text.Span(" / ");
                            text.TotalPages();
                        });
                    });
                });
            });
        })
        .WithMetadata(new DocumentMetadata
        {
            Title = $"{kindLabel} {number}",
            Subject = "Mock informative electronic invoice document",
            Author = "TunisiaEInvoicing",
            Creator = "TunisiaEInvoicing.Modules.Documents",
            Producer = "TunisiaEInvoicing.Modules.Documents",
            Keywords = "invoice, mock, informative",
            CreationDate = deterministicTimestamp,
            ModifiedDate = deterministicTimestamp
        });

        return document.GeneratePdf();
    }

    internal static string SanitizeText(string? input, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var trimmed = input.Trim();
        var sb = new StringBuilder(Math.Min(trimmed.Length, maxLength + 1));

        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch))
            {
                if (ch is '\r' or '\n' or '\t')
                {
                    if (sb.Length > 0 && sb[^1] != ' ')
                    {
                        sb.Append(' ');
                    }
                }

                continue;
            }

            sb.Append(ch);
            if (sb.Length >= maxLength)
            {
                break;
            }
        }

        var normalized = sb.ToString().Trim();
        if (trimmed.Length > maxLength && normalized.Length >= maxLength)
        {
            return string.Concat(normalized.AsSpan(0, Math.Max(0, maxLength - 3)), "...");
        }

        return normalized;
    }

    private static IContainer HeaderCellStyle(IContainer container)
        => container
            .Background(Colors.Grey.Lighten3)
            .BorderBottom(1)
            .BorderColor(Colors.Grey.Medium)
            .PaddingVertical(4)
            .PaddingHorizontal(5);

    private static IContainer BodyCellStyle(IContainer container)
        => container
            .BorderBottom(0.5f)
            .BorderColor(Colors.Grey.Lighten3)
            .PaddingVertical(4)
            .PaddingHorizontal(5);

    private static void RenderTotalRow(ColumnDescriptor column, string label, string value, bool bold)
    {
        column.Item().Row(row =>
        {
            var left = row.RelativeItem().Text(label);
            var right = row.ConstantItem(110).AlignRight().Text(value);
            if (bold)
            {
                left.Bold().FontSize(10);
                right.Bold().FontSize(10);
            }
            else
            {
                left.FontSize(8.8f);
                right.FontSize(8.8f);
            }
        });
    }

    private sealed record RenderedLine(
        int Index,
        string Description,
        string Quantity,
        string UnitPriceExclTax,
        string VatRate,
        string NetAmount,
        string VatAmount);
}
