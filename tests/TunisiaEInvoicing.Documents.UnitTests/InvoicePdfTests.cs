namespace TunisiaEInvoicing.Documents.UnitTests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Documents;
using TunisiaEInvoicing.Modules.Documents.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;
using ZXing;
using ZXing.Common;

public sealed class InvoicePdfTests
{
    [Fact]
    public void MockQrPayloadBuilder_IncludesExpectedFieldsAcrossLifecycleStates()
    {
        var issued = CreateSampleProjection("Invoice", "Issued", documentSha256: null, registrationRef: null);
        var issuedJson = MockQrPayloadBuilder.Serialize(issued);
        using (var doc = JsonDocument.Parse(issuedJson))
        {
            var root = doc.RootElement;
            Assert.Equal("mock-v0", root.GetProperty("v").GetString());
            Assert.True(root.GetProperty("mock").GetBoolean());
            Assert.Contains("MOCK", root.GetProperty("notice").GetString(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal("FAC-2026-000042", root.GetProperty("number").GetString());
            Assert.Equal("Invoice", root.GetProperty("kind").GetString());
            Assert.Equal("1234567/A/A/M/000", root.GetProperty("supplierMf").GetString());
            Assert.Equal("TND", root.GetProperty("currency").GetString());
            Assert.Equal("239.000", root.GetProperty("totalTtc").GetString());
            Assert.Equal("2026-05-10", root.GetProperty("issueDate").GetString());
            Assert.False(root.TryGetProperty("documentSha256", out _));
            Assert.False(root.TryGetProperty("registrationReference", out _));
        }

        var sha256 = new string('a', 64);
        var signed = CreateSampleProjection("Invoice", "Signed", documentSha256: sha256, registrationRef: null);
        using (var doc = JsonDocument.Parse(MockQrPayloadBuilder.Serialize(signed)))
        {
            Assert.Equal(sha256, doc.RootElement.GetProperty("documentSha256").GetString());
            Assert.False(doc.RootElement.TryGetProperty("registrationReference", out _));
        }

        var registered = CreateSampleProjection("CreditNote", "Registered", documentSha256: sha256, registrationRef: "MOCK-0123456789ABCDEF", originalNumber: "FAC-2026-000001");
        using (var doc = JsonDocument.Parse(MockQrPayloadBuilder.Serialize(registered)))
        {
            Assert.Equal("CreditNote", doc.RootElement.GetProperty("kind").GetString());
            Assert.Equal(sha256, doc.RootElement.GetProperty("documentSha256").GetString());
            Assert.Equal("MOCK-0123456789ABCDEF", doc.RootElement.GetProperty("registrationReference").GetString());
        }
    }

    [Fact]
    public void TunisianNumberFormatter_FormatsThreeDecimalsAndTndCurrency()
    {
        Assert.Equal("1250.500", TunisianNumberFormatter.FormatDecimal(1250.5m));
        Assert.Equal("1250.500 TND", TunisianNumberFormatter.FormatMoney(1250.5m));
        Assert.Equal("19 %", TunisianNumberFormatter.FormatVatRate(0.19m));
        Assert.Equal("7 %", TunisianNumberFormatter.FormatVatRate(0.07m));
        Assert.Equal("2026-05-10", TunisianNumberFormatter.FormatDate(new DateOnly(2026, 5, 10)));
    }

    [Fact]
    public void Renderer_RegisteredCreditNote_RendersAllRequiredFieldsMockNoticesMetadataAndDecodableQr()
    {
        var sha = new string('f', 64);
        var model = CreateSampleProjection(
            kind: "CreditNote",
            status: "Registered",
            documentSha256: sha,
            registrationRef: "MOCK-ABCDEF0123456789",
            originalNumber: "FAC-2026-000001",
            customerName: "Société Générale d'Électricité — Café & Hôtel œuf SARL",
            descriptionPrefix: "Prestation d'ingénierie & Étude technique (français)");

        var expectedQrPayload = MockQrPayloadBuilder.Serialize(model);
        var qrPng = MockQrCodeGenerator.GeneratePng(expectedQrPayload);
        var pdfBytes = QuestPdfInvoiceDocumentRenderer.Render(model, qrPng, new DocumentsOptions());

        Assert.True(pdfBytes.Length > 1000);
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(pdfBytes, 0, 5));

        using var pdf = PdfDocument.Open(pdfBytes);
        Assert.True(pdf.NumberOfPages >= 1);

        // Security metadata checks: zero tenantId/userId/machineName leaks
        Assert.DoesNotContain(model.Id.ToString(), pdf.Information.Title ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.MachineName, pdf.Information.Author ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.MachineName, pdf.Information.Creator ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.MachineName, pdf.Information.Producer ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(Environment.UserName, pdf.Information.Author ?? string.Empty, StringComparison.OrdinalIgnoreCase);

        var allText = string.Join("\n", pdf.GetPages().Select(p => p.Text));
        Assert.Contains(QuestPdfInvoiceDocumentRenderer.FrenchMockNotice, allText, StringComparison.Ordinal);
        Assert.Contains(QuestPdfInvoiceDocumentRenderer.EnglishMockNotice, allText, StringComparison.Ordinal);
        Assert.Contains("FAC-2026-000042", allText, StringComparison.Ordinal);
        Assert.Contains("FAC-2026-000001", allText, StringComparison.Ordinal);
        Assert.Contains("1234567/A/A/M/000", allText, StringComparison.Ordinal);
        Assert.Contains("Fournisseur Test SARL", allText, StringComparison.Ordinal);
        Assert.Contains("Société Générale d'Électricité", allText, StringComparison.Ordinal);
        Assert.Contains("200.000 TND", allText, StringComparison.Ordinal);
        Assert.Contains("38.000 TND", allText, StringComparison.Ordinal);
        Assert.Contains("1.000 TND", allText, StringComparison.Ordinal);
        Assert.Contains("239.000 TND", allText, StringComparison.Ordinal);
        Assert.Contains("MOCK-ABCDEF0123456789", allText, StringComparison.Ordinal);
        Assert.Contains(sha, allText, StringComparison.Ordinal);

        var decodedQr = DecodeFirstQrCodeFromPdf(pdf);
        Assert.Equal(expectedQrPayload, decodedQr);
    }

    [Fact]
    public void Renderer_ManyLinesAndLongText_PaginatesWithoutExceptionAndRepeatsNotice()
    {
        var veryLongDescription = new string('É', 2000) + " TAIL_SHOULD_TRUNCATE";
        var veryLongParty = new string('A', 2000) + "\r\n\t\0SECRET_TAIL";
        var lines = Enumerable.Range(1, 150)
            .Select(i => new InvoiceLineContractDto(
                Guid.NewGuid(),
                i == 1 ? veryLongDescription : $"Ligne facturation numéro {i} — service mensuel",
                1.000m,
                10.000m,
                0.19m,
                10.000m,
                1.900m))
            .ToList();

        var totals = new InvoiceTotalsContractDto(
            [new InvoiceVatSummaryContractDto(0.19m, 1500.000m, 285.000m)],
            1500.000m,
            285.000m,
            1.000m,
            1786.000m);

        var projection = new InvoicePdfProjectionDto(
            Guid.NewGuid(),
            "Invoice",
            "Issued",
            "FAC-2026-000150",
            null,
            new DateOnly(2026, 5, 10),
            new DateTimeOffset(2026, 5, 10, 10, 0, 0, TimeSpan.Zero),
            null,
            null,
            null,
            null,
            null,
            null,
            "1234567/A/A/M/000",
            veryLongParty,
            veryLongParty,
            new InvoiceCustomerContractDto(veryLongParty, veryLongParty, "7654321/B/B/M/000"),
            lines,
            totals,
            null);

        var qrPng = MockQrCodeGenerator.GeneratePng(MockQrPayloadBuilder.Serialize(projection));
        var pdfBytes = QuestPdfInvoiceDocumentRenderer.Render(projection, qrPng, new DocumentsOptions());

        using var pdf = PdfDocument.Open(pdfBytes);
        Assert.True(pdf.NumberOfPages >= 4, $"Expected multi-page pagination for 150 lines, got {pdf.NumberOfPages} page(s).");

        foreach (var page in pdf.GetPages())
        {
            Assert.Contains(QuestPdfInvoiceDocumentRenderer.FrenchMockNotice, page.Text, StringComparison.Ordinal);
            Assert.Contains(QuestPdfInvoiceDocumentRenderer.EnglishMockNotice, page.Text, StringComparison.Ordinal);
        }

        var fullText = string.Join("\n", pdf.GetPages().Select(p => p.Text));
        Assert.DoesNotContain("TAIL_SHOULD_TRUNCATE", fullText, StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_TAIL", fullText, StringComparison.Ordinal);
        Assert.Contains("1786.000 TND", fullText, StringComparison.Ordinal);
    }

    [Fact]
    public void Renderer_MultipleDistinctLines_PairsEachDescriptionRowWithOwnNetAndVat()
    {
        var baseTime = new DateTimeOffset(2026, 5, 10, 12, 0, 0, TimeSpan.Zero);
        var projection = new InvoicePdfProjectionDto(
            Guid.NewGuid(),
            "Invoice",
            "Issued",
            "FAC-2026-000777",
            null,
            new DateOnly(2026, 5, 10),
            baseTime,
            null,
            null,
            null,
            null,
            null,
            null,
            "1234567/A/A/M/000",
            "Fournisseur Multi SARL",
            "Tunis",
            new InvoiceCustomerContractDto("Client Multi SARL", "Sfax", "7654321/B/B/M/000"),
            [
                new InvoiceLineContractDto(Guid.NewGuid(), "ALPHA_AUDIT_7PCT", 2.000m, 100.000m, 0.07m, 200.000m, 14.000m),
                new InvoiceLineContractDto(Guid.NewGuid(), "BRAVO_HARDWARE_13PCT", 3.000m, 250.000m, 0.13m, 750.000m, 97.500m),
                new InvoiceLineContractDto(Guid.NewGuid(), "CHARLIE_LICENSE_19PCT", 5.000m, 40.000m, 0.19m, 200.000m, 38.000m),
                new InvoiceLineContractDto(Guid.NewGuid(), "DELTA_SUPPORT_7PCT", 7.000m, 10.000m, 0.07m, 70.000m, 4.900m)
            ],
            new InvoiceTotalsContractDto(
                [
                    new InvoiceVatSummaryContractDto(0.07m, 270.000m, 18.900m),
                    new InvoiceVatSummaryContractDto(0.13m, 750.000m, 97.500m),
                    new InvoiceVatSummaryContractDto(0.19m, 200.000m, 38.000m)
                ],
                1220.000m,
                154.400m,
                1.000m,
                1375.400m),
            null);

        var qrPng = MockQrCodeGenerator.GeneratePng(MockQrPayloadBuilder.Serialize(projection));
        var pdfBytes = QuestPdfInvoiceDocumentRenderer.Render(projection, qrPng, new DocumentsOptions());

        using var pdf = PdfDocument.Open(pdfBytes);
        var rows = ExtractVisualRows(pdf);

        AssertRowContainsValues(rows, "ALPHA_AUDIT_7PCT", "2.000", "100.000", "7 %", "200.000", "14.000");
        AssertRowContainsValues(rows, "BRAVO_HARDWARE_13PCT", "3.000", "250.000", "13 %", "750.000", "97.500");
        AssertRowContainsValues(rows, "CHARLIE_LICENSE_19PCT", "5.000", "40.000", "19 %", "200.000", "38.000");
        AssertRowContainsValues(rows, "DELTA_SUPPORT_7PCT", "7.000", "10.000", "7 %", "70.000", "4.900");
    }

    [Fact]
    public void Renderer_AtDomainMax500Lines_SucceedsWithinByteBounds()
    {
        var projection = CreateSampleProjectionWithLines(lineCount: 500);
        var options = new DocumentsOptions();
        var qrPng = MockQrCodeGenerator.GeneratePng(MockQrPayloadBuilder.Serialize(projection));

        var pdfBytes = QuestPdfInvoiceDocumentRenderer.Render(projection, qrPng, options);

        Assert.InRange(pdfBytes.Length, 1024, options.MaxPdfBytes);
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(pdfBytes, 0, 5));

        using var pdf = PdfDocument.Open(pdfBytes);
        var fullText = string.Join("\n", pdf.GetPages().Select(p => p.Text));
        Assert.Contains("Item 1", fullText, StringComparison.Ordinal);
        Assert.Contains("Item 500", fullText, StringComparison.Ordinal);
        Assert.Contains("5951.000 TND", fullText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task InvoicePdfService_ReturnsNullWhenMissing_ThrowsExplicitLimitAboveCap_AndWrapsTimeoutOrRenderFailuresSafely()
    {
        var tenantId = TenantId.New();
        var tenantContext = new FixedTenantContext(tenantId);
        var limitedOptions = Options.Create(new DocumentsOptions { MaxLines = 1 });
        var sinkLogger = new CaptureLogger<InvoicePdfService>();

        var missingService = new InvoicePdfService(
            new StubReadService(null),
            tenantContext,
            limitedOptions,
            sinkLogger);

        Assert.Null(await missingService.GenerateInvoicePdfAsync(Guid.NewGuid(), CancellationToken.None));

        var limitService = new InvoicePdfService(
            new StubReadService(CreateSampleProjectionWithLines(lineCount: 2)),
            tenantContext,
            limitedOptions,
            sinkLogger);

        var limitEx = await Assert.ThrowsAsync<InvoicePdfLineLimitExceededException>(
            () => limitService.GenerateInvoicePdfAsync(Guid.NewGuid(), CancellationToken.None));
        Assert.Equal(1, limitEx.MaxLines);
        Assert.Empty(sinkLogger.Messages);

        var crashingService = new InvoicePdfService(
            new StubReadService(CreateSampleProjectionWithLines(lineCount: 1)),
            tenantContext,
            limitedOptions,
            sinkLogger,
            (_, _, _) => throw new InvalidOperationException("SECRET_CRASH_DETAILS"));

        var crashInvoiceId = Guid.NewGuid();
        await Assert.ThrowsAsync<InvoicePdfGenerationException>(
            () => crashingService.GenerateInvoicePdfAsync(crashInvoiceId, CancellationToken.None));
        Assert.Single(sinkLogger.Messages);
        Assert.Contains(crashInvoiceId.ToString(), sinkLogger.Messages[0], StringComparison.Ordinal);
        Assert.Contains(tenantId.Value.ToString(), sinkLogger.Messages[0], StringComparison.Ordinal);
        Assert.DoesNotContain("SECRET_CRASH_DETAILS", sinkLogger.Messages[0], StringComparison.Ordinal);

        var timeoutOptions = Options.Create(new DocumentsOptions { MaxGenerationTime = TimeSpan.FromMilliseconds(35) });
        var timeoutLogger = new CaptureLogger<InvoicePdfService>();
        var gate = new ManualResetEventSlim(false);
        try
        {
            var timedOutService = new InvoicePdfService(
                new StubReadService(CreateSampleProjectionWithLines(lineCount: 1)),
                tenantContext,
                timeoutOptions,
                timeoutLogger,
                (_, _, _) =>
                {
                    gate.Wait(TimeSpan.FromSeconds(2));
                    return [0x25, 0x50, 0x44, 0x46, 0x2D];
                });

            var timeoutInvoiceId = Guid.NewGuid();
            await Assert.ThrowsAsync<InvoicePdfGenerationException>(
                () => timedOutService.GenerateInvoicePdfAsync(timeoutInvoiceId, CancellationToken.None));
            Assert.Single(timeoutLogger.Messages);
            Assert.Contains(nameof(TimeoutException), timeoutLogger.Messages[0], StringComparison.Ordinal);
        }
        finally
        {
            gate.Set();
        }
    }

    private static List<string> ExtractVisualRows(PdfDocument pdf)
    {
        var rows = new List<string>();
        foreach (var page in pdf.GetPages())
        {
            var words = page.GetWords().ToList();
            var bands = new List<(double Y, List<Word> Words)>();
            foreach (var word in words.OrderByDescending(w => w.BoundingBox.Bottom).ThenBy(w => w.BoundingBox.Left))
            {
                var band = bands.FirstOrDefault(b => Math.Abs(b.Y - word.BoundingBox.Bottom) <= 3.0);
                if (band.Words is null)
                {
                    bands.Add((word.BoundingBox.Bottom, [word]));
                }
                else
                {
                    band.Words.Add(word);
                }
            }

            foreach (var (_, bandWords) in bands.OrderByDescending(b => b.Y))
            {
                rows.Add(string.Join(" ", bandWords.OrderBy(w => w.BoundingBox.Left).Select(w => w.Text)));
            }
        }

        return rows;
    }

    private static void AssertRowContainsValues(List<string> rows, params string[] expectedTokens)
    {
        var row = rows.FirstOrDefault(r => expectedTokens.All(t => r.Contains(t, StringComparison.Ordinal)));
        Assert.True(
            row is not null,
            $"No extracted PDF row contained all tokens [{string.Join(", ", expectedTokens)}]. Extracted sample rows: {string.Join(" | ", rows.Take(25))}");
    }

    private static string DecodeFirstQrCodeFromPdf(PdfDocument pdf)
    {
        var reader = new BarcodeReaderGeneric
        {
            AutoRotate = true,
            Options = new DecodingOptions
            {
                TryHarder = true,
                TryInverted = true,
                CharacterSet = "UTF-8",
                PossibleFormats = [BarcodeFormat.QR_CODE]
            }
        };

        foreach (var page in pdf.GetPages())
        {
            foreach (var image in page.GetImages())
            {
                if (!TryDecodeImage(image, reader, out var decoded))
                {
                    continue;
                }

                return decoded;
            }
        }

        throw new Xunit.Sdk.XunitException("No decodable QR code image was found in the rendered PDF.");
    }

    private static bool TryDecodeImage(IPdfImage image, BarcodeReaderGeneric reader, out string text)
    {
        text = string.Empty;
        if (!image.TryGetBytesAsMemory(out var memory))
        {
            return false;
        }

        var raw = memory.ToArray();
        var width = image.WidthInSamples;
        var height = image.HeightInSamples;
        if (width <= 0 || height <= 0)
        {
            return false;
        }

        RGBLuminanceSource.BitmapFormat? format = null;
        byte[] pixelBytes = raw;

        if (raw.Length == width * height * 3)
        {
            format = RGBLuminanceSource.BitmapFormat.RGB24;
        }
        else if (raw.Length == width * height * 4)
        {
            format = RGBLuminanceSource.BitmapFormat.RGBA32;
        }
        else if (raw.Length == width * height)
        {
            format = RGBLuminanceSource.BitmapFormat.Gray8;
        }
        else if (image.BitsPerComponent == 1)
        {
            var stride = (width + 7) / 8;
            if (raw.Length >= stride * height)
            {
                pixelBytes = new byte[width * height];
                for (var y = 0; y < height; y++)
                {
                    for (var x = 0; x < width; x++)
                    {
                        var b = raw[y * stride + (x >> 3)];
                        var bit = (b >> (7 - (x & 7))) & 1;
                        pixelBytes[y * width + x] = bit == 1 ? (byte)255 : (byte)0;
                    }
                }

                format = RGBLuminanceSource.BitmapFormat.Gray8;
            }
        }

        if (format is null)
        {
            return false;
        }

        var source = new RGBLuminanceSource(pixelBytes, width, height, format.Value);
        var result = reader.Decode(source);
        if (result is null || string.IsNullOrEmpty(result.Text))
        {
            return false;
        }

        text = result.Text;
        return true;
    }

    private static InvoicePdfProjectionDto CreateSampleProjection(
        string kind,
        string status,
        string? documentSha256,
        string? registrationRef,
        string? originalNumber = null,
        string customerName = "Client Test SARL",
        string descriptionPrefix = "Service Conseil")
    {
        var baseTime = new DateTimeOffset(2026, 5, 10, 12, 0, 0, TimeSpan.Zero);
        return new InvoicePdfProjectionDto(
            Guid.NewGuid(),
            kind,
            status,
            "FAC-2026-000042",
            originalNumber,
            new DateOnly(2026, 5, 10),
            baseTime,
            documentSha256 is null ? null : baseTime.AddMinutes(5),
            registrationRef is null && !string.Equals(status, "Submitted", StringComparison.Ordinal) ? null : baseTime.AddMinutes(10),
            registrationRef is null ? null : baseTime.AddMinutes(12),
            registrationRef,
            null,
            null,
            "1234567/A/A/M/000",
            "Fournisseur Test SARL",
            "15 Rue de Liberté, Tunis",
            new InvoiceCustomerContractDto(customerName, "20 Avenue Habib Bourguiba, Tunis", "7654321/B/B/M/000"),
            [new InvoiceLineContractDto(Guid.NewGuid(), descriptionPrefix, 2.000m, 100.000m, 0.19m, 200.000m, 38.000m)],
            new InvoiceTotalsContractDto(
                [new InvoiceVatSummaryContractDto(0.19m, 200.000m, 38.000m)],
                200.000m,
                38.000m,
                1.000m,
                239.000m),
            documentSha256);
    }

    private static InvoicePdfProjectionDto CreateSampleProjectionWithLines(int lineCount)
    {
        var lines = Enumerable.Range(1, lineCount)
            .Select(i => new InvoiceLineContractDto(Guid.NewGuid(), $"Item {i}", 1m, 10m, 0.19m, 10m, 1.9m))
            .ToList();

        return new InvoicePdfProjectionDto(
            Guid.NewGuid(),
            "Invoice",
            "Issued",
            "FAC-2026-000099",
            null,
            new DateOnly(2026, 5, 10),
            new DateTimeOffset(2026, 5, 10, 12, 0, 0, TimeSpan.Zero),
            null,
            null,
            null,
            null,
            null,
            null,
            "1234567/A/A/M/000",
            "Supplier SARL",
            "Tunis",
            new InvoiceCustomerContractDto("Customer", "Tunis", null),
            lines,
            new InvoiceTotalsContractDto(
                [new InvoiceVatSummaryContractDto(0.19m, lineCount * 10m, lineCount * 1.9m)],
                lineCount * 10m,
                lineCount * 1.9m,
                1.000m,
                lineCount * 11.9m + 1.000m),
            null);
    }

    private sealed class FixedTenantContext(TenantId tenantId) : ITenantContext
    {
        public TenantId CurrentTenantId { get; } = tenantId;
    }

    private sealed class StubReadService(InvoicePdfProjectionDto? projection) : IInvoicePdfReadService
    {
        public Task<InvoicePdfProjectionDto?> GetPdfProjectionAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => Task.FromResult(projection);
    }

    private sealed class CaptureLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));
    }
}
