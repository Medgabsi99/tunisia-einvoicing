namespace TunisiaEInvoicing.Api.IntegrationTests;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TunisiaEInvoicing.Api.Contracts.Invoices;
using TunisiaEInvoicing.Api.Endpoints;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Domain;
using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Persistence;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using Xunit;
using ZXing;
using ZXing.Common;

[Collection(ApiPostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class InvoicePdfApiIntegrationTests
{
    private readonly ApiPostgresFixture _fixture;

    public InvoicePdfApiIntegrationTests(ApiPostgresFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task GetPdf_AuthValidationDraft409TenantIsolationAuditorAllowedAndRegisteredCreditNote_WorksEndToEnd()
    {
        var (tenantA, adminA, auditorA, adminB, password) = await SeedTwoTenantUsersAsync();

        using var factory = _fixture.CreateApiFactory();
        var unauthClient = factory.CreateClient();
        var clientAdminA = factory.CreateClient();
        var clientAuditorA = factory.CreateClient();
        var clientAdminB = factory.CreateClient();

        clientAdminA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientAdminA, adminA, password));
        clientAuditorA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientAuditorA, auditorA, password));
        clientAdminB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientAdminB, adminB, password));

        // 1. Unauthenticated -> 401; Invalid GUID -> 400 request.invalid_id; Missing -> 404 invoice.not_found
        Assert.Equal(HttpStatusCode.Unauthorized, (await unauthClient.GetAsync($"/api/v1/invoices/{Guid.NewGuid()}/pdf")).StatusCode);
        await AssertProblemDetailsAsync(await clientAdminA.GetAsync("/api/v1/invoices/invalid-guid/pdf"), HttpStatusCode.BadRequest, "request.invalid_id");
        await AssertProblemDetailsAsync(await clientAdminA.GetAsync($"/api/v1/invoices/{Guid.NewGuid()}/pdf"), HttpStatusCode.NotFound, "invoice.not_found");

        // 2. Draft -> 409 invoice.draft_pdf_not_allowed
        var createResp = await clientAdminA.PostAsJsonAsync("/api/v1/invoices", new
        {
            issueDate = "2026-05-10",
            customer = new
            {
                name = "Société Client Électricité SARL",
                address = "15 Avenue de Paris, Tunis",
                matriculeFiscal = "7654321/B/B/M/000"
            },
            lines = new[]
            {
                new
                {
                    description = "Étude technique et développement logiciel",
                    quantity = 2.000m,
                    unitPriceExclTax = 100.000m,
                    vatRate = 0.19m
                }
            }
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var draft = (await createResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>())!;

        await AssertProblemDetailsAsync(await clientAdminA.GetAsync($"/api/v1/invoices/{draft.Id}/pdf"), HttpStatusCode.Conflict, "invoice.draft_pdf_not_allowed");

        // 3. Cross-tenant access on Draft or Issued -> 404 invoice.not_found
        await AssertProblemDetailsAsync(await clientAdminB.GetAsync($"/api/v1/invoices/{draft.Id}/pdf"), HttpStatusCode.NotFound, "invoice.not_found");

        // 4. Issue invoice -> Auditor can download 200 PDF with expected headers, totals, MOCK notice, and QR
        var issueResp = await clientAdminA.PostAsync($"/api/v1/invoices/{draft.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, issueResp.StatusCode);
        var issued = (await issueResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>())!;
        Assert.NotNull(issued.Number);

        await AssertProblemDetailsAsync(await clientAdminB.GetAsync($"/api/v1/invoices/{draft.Id}/pdf"), HttpStatusCode.NotFound, "invoice.not_found");

        var auditorPdfResp = await clientAuditorA.GetAsync($"/api/v1/invoices/{draft.Id}/pdf");
        Assert.Equal(HttpStatusCode.OK, auditorPdfResp.StatusCode);
        AssertPdfHeaders(auditorPdfResp, issued.Number!);
        var issuedPdfBytes = await auditorPdfResp.Content.ReadAsByteArrayAsync();
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(issuedPdfBytes, 0, 5));

        using (var pdf = PdfDocument.Open(issuedPdfBytes))
        {
            var text = string.Join("\n", pdf.GetPages().Select(p => p.Text));
            Assert.Contains(issued.Number!, text, StringComparison.Ordinal);
            Assert.Contains("Document informatif – non validé par TTN / MOCK", text, StringComparison.Ordinal);
            Assert.Contains("Informative document – not validated by TTN / MOCK", text, StringComparison.Ordinal);
            Assert.Contains("200.000 TND", text, StringComparison.Ordinal);
            Assert.Contains("38.000 TND", text, StringComparison.Ordinal);
            Assert.Contains("1.000 TND", text, StringComparison.Ordinal);
            Assert.Contains("239.000 TND", text, StringComparison.Ordinal);
            Assert.Contains("Société Client Électricité SARL", text, StringComparison.Ordinal);

            var decodedQr = DecodeFirstQrCodeFromPdf(pdf);
            using var qrDoc = JsonDocument.Parse(decodedQr);
            Assert.Equal("mock-v0", qrDoc.RootElement.GetProperty("v").GetString());
            Assert.Equal(issued.Number, qrDoc.RootElement.GetProperty("number").GetString());
            Assert.Equal("239.000", qrDoc.RootElement.GetProperty("totalTtc").GetString());
            Assert.False(qrDoc.RootElement.TryGetProperty("documentSha256", out _));
            Assert.False(qrDoc.RootElement.TryGetProperty("registrationReference", out _));
        }

        // 5. Sign + enqueue + mark Registered via Invoicing contract + create a Registered Credit Note -> verify reference, SHA-256, and original invoice ref
        var signResp = await clientAdminA.PostAsync($"/api/v1/invoices/{draft.Id}/sign", null);
        Assert.Equal(HttpStatusCode.OK, signResp.StatusCode);
        var xmlBytes = await (await clientAdminA.GetAsync($"/api/v1/invoices/{draft.Id}/signed-document")).Content.ReadAsByteArrayAsync();
        var docSha = Convert.ToHexStringLower(SHA256.HashData(xmlBytes));

        var submitResp = await clientAdminA.PostAsync($"/api/v1/invoices/{draft.Id}/submit", null);
        Assert.Equal(HttpStatusCode.Accepted, submitResp.StatusCode);

        const string mockRegRef = "MOCK-1234567890ABCDEF";
        using (var scope = factory.Services.CreateScope())
        {
            var setter = scope.ServiceProvider.GetRequiredService<BackgroundTenantContext>();
            setter.SetTenant(tenantA);
            try
            {
                var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
                var stateSvc = scope.ServiceProvider.GetRequiredService<IInvoiceSubmissionStateService>();
                await uow.BeginTransactionAsync();
                await stateSvc.MarkRegisteredAsync(new RegisterInvoiceReceiptCommand(
                    draft.Id,
                    mockRegRef,
                    docSha,
                    DateTimeOffset.UtcNow,
                    "mock.jws.receipt",
                    "k1"));
                await uow.CommitAsync();
            }
            finally
            {
                setter.Clear();
            }
        }

        var regPdfResp = await clientAdminA.GetAsync($"/api/v1/invoices/{draft.Id}/pdf");
        Assert.Equal(HttpStatusCode.OK, regPdfResp.StatusCode);
        AssertPdfHeaders(regPdfResp, issued.Number!);
        var regPdfBytes = await regPdfResp.Content.ReadAsByteArrayAsync();
        using (var pdf = PdfDocument.Open(regPdfBytes))
        {
            var text = string.Join("\n", pdf.GetPages().Select(p => p.Text));
            Assert.Contains(mockRegRef, text, StringComparison.Ordinal);
            Assert.Contains(docSha, text, StringComparison.Ordinal);

            var decodedQr = DecodeFirstQrCodeFromPdf(pdf);
            using var qrDoc = JsonDocument.Parse(decodedQr);
            Assert.Equal(docSha, qrDoc.RootElement.GetProperty("documentSha256").GetString());
            Assert.Equal(mockRegRef, qrDoc.RootElement.GetProperty("registrationReference").GetString());
        }

        // Credit note PDF includes original invoice reference
        var cnResp = await clientAdminA.PostAsJsonAsync($"/api/v1/invoices/{draft.Id}/credit-notes", new
        {
            issueDate = "2026-05-11",
            lines = new[]
            {
                new
                {
                    description = "Avoir partiel sur étude technique",
                    quantity = 1.000m,
                    unitPriceExclTax = 50.000m,
                    vatRate = 0.19m
                }
            }
        });
        Assert.Equal(HttpStatusCode.Created, cnResp.StatusCode);
        var cnDraft = (await cnResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>())!;
        var cnIssued = (await (await clientAdminA.PostAsync($"/api/v1/invoices/{cnDraft.Id}/issue", null))
            .Content.ReadFromJsonAsync<InvoiceDetailResponse>())!;

        var cnPdfResp = await clientAdminA.GetAsync($"/api/v1/invoices/{cnDraft.Id}/pdf");
        Assert.Equal(HttpStatusCode.OK, cnPdfResp.StatusCode);
        AssertPdfHeaders(cnPdfResp, cnIssued.Number!);
        using (var cnPdf = PdfDocument.Open(await cnPdfResp.Content.ReadAsByteArrayAsync()))
        {
            var cnText = string.Join("\n", cnPdf.GetPages().Select(p => p.Text));
            Assert.Contains(cnIssued.Number!, cnText, StringComparison.Ordinal);
            Assert.Contains(issued.Number!, cnText, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task GetPdf_ManyLinesAndLongPersistedText_PaginatesCleanlyAndReturns200()
    {
        var (_, adminA, _, _, password) = await SeedTwoTenantUsersAsync();

        using var factory = _fixture.CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, adminA, password));

        var longDescription = new string('X', 220) + " END_LINE";
        var lines = Enumerable.Range(1, 120)
            .Select(i => new
            {
                description = i == 1 ? longDescription : $"Consulting service item {i:000}",
                quantity = 1.000m,
                unitPriceExclTax = 10.000m,
                vatRate = 0.19m
            })
            .ToArray();

        var createResp = await client.PostAsJsonAsync("/api/v1/invoices", new
        {
            issueDate = "2026-05-10",
            customer = new
            {
                name = new string('N', 150),
                address = new string('A', 200),
                matriculeFiscal = "7654321/B/B/M/000"
            },
            lines
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var draft = (await createResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>())!;

        var issueResp = await client.PostAsync($"/api/v1/invoices/{draft.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, issueResp.StatusCode);
        var issued = (await issueResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>())!;

        var pdfResp = await client.GetAsync($"/api/v1/invoices/{draft.Id}/pdf");
        Assert.Equal(HttpStatusCode.OK, pdfResp.StatusCode);
        AssertPdfHeaders(pdfResp, issued.Number!);

        var pdfBytes = await pdfResp.Content.ReadAsByteArrayAsync();
        using var pdf = PdfDocument.Open(pdfBytes);
        Assert.True(pdf.NumberOfPages >= 3, $"Expected >= 3 pages for 120 lines, got {pdf.NumberOfPages}.");
        foreach (var page in pdf.GetPages())
        {
            Assert.Contains("Document informatif – non validé par TTN / MOCK", page.Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task GetPdf_MultipleDistinctLines_PreservesInsertionOrderAndPairsEachLineWithItsOwnNetAndVat()
    {
        var (tenantA, adminA, _, _, password) = await SeedTwoTenantUsersAsync();

        // Insert Draft and 4 lines directly via SQL in order [ALPHA (ffff...), BRAVO (bbbb...), CHARLIE (5555...), DELTA (1111...)]
        // so physical heap order differs strictly from Guid PK order (bypassing EF ChangeTracker insert sorting).
        var draftId = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using var invCmd = new NpgsqlCommand(@"
INSERT INTO invoicing.invoices
(id, tenant_id, kind, status, issue_date, supplier_matricule_fiscal, supplier_legal_name, supplier_address, customer_name, customer_address, customer_matricule_fiscal)
VALUES
(@id, @tenantId, 1, 1, '2026-05-10', '1234567/A/A/M/000', 'Tenant A PDF SARL', 'Tunis A', 'Client Ordre SARL', 'Tunis', '7654321/B/B/M/000');", conn);
            invCmd.Parameters.AddWithValue("id", draftId);
            invCmd.Parameters.AddWithValue("tenantId", tenantA.Value);
            await invCmd.ExecuteNonQueryAsync();

            var sqlLines = new (Guid LineId, string Desc, decimal Qty, decimal Price, decimal Vat)[]
            {
                (Guid.Parse("ffffffff-0000-0000-0000-000000000001"), "ALPHA_AUDIT_7PCT", 2.000m, 100.000m, 0.07m),
                (Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002"), "BRAVO_GOODS_13PCT", 3.000m, 250.000m, 0.13m),
                (Guid.Parse("55555555-0000-0000-0000-000000000003"), "CHARLIE_SRV_19PCT", 5.000m, 40.000m, 0.19m),
                (Guid.Parse("11111111-0000-0000-0000-000000000004"), "DELTA_FEES_7PCT", 7.000m, 10.000m, 0.07m)
            };

            foreach (var l in sqlLines)
            {
                await using var lineCmd = new NpgsqlCommand(@"
INSERT INTO invoicing.invoice_lines
(id, invoice_id, tenant_id, description, quantity, unit_price_excl_tax, vat_rate)
VALUES
(@id, @invoiceId, @tenantId, @desc, @qty, @price, @vat);", conn);
                lineCmd.Parameters.AddWithValue("id", l.LineId);
                lineCmd.Parameters.AddWithValue("invoiceId", draftId);
                lineCmd.Parameters.AddWithValue("tenantId", tenantA.Value);
                lineCmd.Parameters.AddWithValue("desc", l.Desc);
                lineCmd.Parameters.AddWithValue("qty", l.Qty);
                lineCmd.Parameters.AddWithValue("price", l.Price);
                lineCmd.Parameters.AddWithValue("vat", l.Vat);
                await lineCmd.ExecuteNonQueryAsync();
            }
        }

        using var factory = _fixture.CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, adminA, password));

        var issueResp = await client.PostAsync($"/api/v1/invoices/{draftId}/issue", null);
        Assert.Equal(HttpStatusCode.OK, issueResp.StatusCode);
        var issued = (await issueResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>())!;

        var pdfResp = await client.GetAsync($"/api/v1/invoices/{draftId}/pdf");
        Assert.Equal(HttpStatusCode.OK, pdfResp.StatusCode);

        var pdfBytes = await pdfResp.Content.ReadAsByteArrayAsync();
        using var pdf = PdfDocument.Open(pdfBytes);
        var rows = ExtractVisualRows(pdf);

        Assert.Equal(4, issued.Lines.Count);
        for (var i = 0; i < issued.Lines.Count; i++)
        {
            var line = issued.Lines[i];
            var vatPct = $"{(line.VatRate * 100m):0.##} %";
            AssertRowContainsValues(
                rows,
                $"{i + 1}",
                line.Description,
                line.Quantity.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture),
                line.UnitPriceExclTax.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture),
                vatPct,
                line.NetAmount.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture),
                line.VatAmount.ToString("0.000", System.Globalization.CultureInfo.InvariantCulture));
        }

        AssertRowContainsValues(rows, "ALPHA_AUDIT_7PCT", "2.000", "100.000", "7 %", "200.000", "14.000");
        AssertRowContainsValues(rows, "BRAVO_GOODS_13PCT", "3.000", "250.000", "13 %", "750.000", "97.500");
        AssertRowContainsValues(rows, "CHARLIE_SRV_19PCT", "5.000", "40.000", "19 %", "200.000", "38.000");
        AssertRowContainsValues(rows, "DELTA_FEES_7PCT", "7.000", "10.000", "7 %", "70.000", "4.900");
    }

    [Fact]
    public async Task GetPdf_AtDomainMaximum500Lines_Returns200AndValidPdf()
    {
        var (_, adminA, _, _, password) = await SeedTwoTenantUsersAsync();

        using var factory = _fixture.CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, adminA, password));

        var lines = Enumerable.Range(1, Invoice.MaxLines)
            .Select(i => new
            {
                description = $"L{i:000}",
                quantity = 1.000m,
                unitPriceExclTax = 10.000m,
                vatRate = 0.19m
            })
            .ToArray();

        var createResp = await client.PostAsJsonAsync("/api/v1/invoices", new
        {
            issueDate = "2026-05-10",
            customer = new
            {
                name = "Client Max500 SARL",
                address = "10 Rue Max, Tunis",
                matriculeFiscal = "7654321/B/B/M/000"
            },
            lines
        });
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var draft = (await createResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>())!;

        var issueResp = await client.PostAsync($"/api/v1/invoices/{draft.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, issueResp.StatusCode);
        var issued = (await issueResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>())!;

        var pdfResp = await client.GetAsync($"/api/v1/invoices/{draft.Id}/pdf");
        Assert.Equal(HttpStatusCode.OK, pdfResp.StatusCode);
        AssertPdfHeaders(pdfResp, issued.Number!);

        var pdfBytes = await pdfResp.Content.ReadAsByteArrayAsync();
        Assert.Equal("%PDF-", Encoding.ASCII.GetString(pdfBytes, 0, 5));

        using var pdf = PdfDocument.Open(pdfBytes);
        var fullText = string.Join("\n", pdf.GetPages().Select(p => p.Text));
        Assert.Contains("L001", fullText, StringComparison.Ordinal);
        Assert.Contains("L500", fullText, StringComparison.Ordinal);
        Assert.Contains("5951.000 TND", fullText, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetPdf_NonDraftInvoiceWithNullTotals_Returns500IntegrityErrorNotDraft409()
    {
        var (tenantA, adminA, _, _, password) = await SeedTwoTenantUsersAsync();

        var corruptInvoiceId = Guid.NewGuid();
        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(@"
INSERT INTO invoicing.invoices
(id, tenant_id, kind, status, number, issue_date, issued_at, supplier_matricule_fiscal, customer_name, customer_address, content_hash)
VALUES
(@id, @tenantId, 1, 2, 'FAC-2026-999001', '2026-05-10', NOW(), '1234567/A/A/M/000', 'Client', 'Tunis', @hash);", conn);
            cmd.Parameters.AddWithValue("id", corruptInvoiceId);
            cmd.Parameters.AddWithValue("tenantId", tenantA.Value);
            cmd.Parameters.AddWithValue("hash", new string('a', 64));
            await cmd.ExecuteNonQueryAsync();
        }

        using var factory = _fixture.CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, adminA, password));

        var resp = await client.GetAsync($"/api/v1/invoices/{corruptInvoiceId}/pdf");
        await AssertProblemDetailsAsync(resp, HttpStatusCode.InternalServerError, "invoice.integrity_check_failed");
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

    private static void AssertPdfHeaders(HttpResponseMessage response, string expectedNumber)
    {
        Assert.Equal("application/pdf", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal($"attachment; filename={expectedNumber}.pdf", response.Content.Headers.ContentDisposition?.ToString()?.Replace("\"", string.Empty, StringComparison.Ordinal));
        Assert.Contains($"{expectedNumber}.pdf", response.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());
        Assert.True(response.Headers.TryGetValues("X-Content-Type-Options", out var nosniff));
        Assert.Equal("nosniff", nosniff.Single());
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
                if (!image.TryGetBytesAsMemory(out var memory))
                {
                    continue;
                }

                var raw = memory.ToArray();
                var width = image.WidthInSamples;
                var height = image.HeightInSamples;
                if (width <= 0 || height <= 0)
                {
                    continue;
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
                    continue;
                }

                var source = new RGBLuminanceSource(pixelBytes, width, height, format.Value);
                var result = reader.Decode(source);
                if (result is not null && !string.IsNullOrEmpty(result.Text))
                {
                    return result.Text;
                }
            }
        }

        throw new Xunit.Sdk.XunitException("No decodable QR code image was found in the rendered PDF.");
    }

    private async Task<(TenantId TenantA, string AdminA, string AuditorA, string AdminB, string Password)> SeedTwoTenantUsersAsync()
    {
        var tenantA = TenantId.New();
        var tenantB = TenantId.New();
        var hasher = new PasswordHasher<User>();
        const string password = "StrongPdfMultiP@ss#2026!";

        var adminA = $"pdf-adm-a-{Guid.NewGuid():N}@a.tn";
        var auditorA = $"pdf-aud-a-{Guid.NewGuid():N}@a.tn";
        var adminB = $"pdf-adm-b-{Guid.NewGuid():N}@b.tn";
        var now = DateTimeOffset.UtcNow;

        await using var db = _fixture.CreateIdentityContext();
        db.Users.AddRange(
            new User(Guid.NewGuid(), tenantA, adminA, hasher.HashPassword(null!, password), UserRole.Admin, now, true),
            new User(Guid.NewGuid(), tenantA, auditorA, hasher.HashPassword(null!, password), UserRole.Auditor, now, true),
            new User(Guid.NewGuid(), tenantB, adminB, hasher.HashPassword(null!, password), UserRole.Admin, now, true));
        await db.SaveChangesAsync();

        await using var invDbA = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantA));
        invDbA.TenantProfiles.Add(new TenantProfile(tenantA, "Tenant A PDF SARL", "1234567/A/A/M/000", "Tunis A", now));
        await invDbA.SaveChangesAsync();

        await using var invDbB = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantB));
        invDbB.TenantProfiles.Add(new TenantProfile(tenantB, "Tenant B PDF SARL", "2234567/B/B/M/000", "Tunis B", now));
        await invDbB.SaveChangesAsync();

        return (tenantA, adminA, auditorA, adminB, password);
    }

    private static async Task<string> LoginAsync(HttpClient client, string email, string password)
    {
        var resp = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, password));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var login = await resp.Content.ReadFromJsonAsync<LoginResponse>();
        Assert.NotNull(login);
        return login!.AccessToken;
    }

    private static async Task AssertProblemDetailsAsync(
        HttpResponseMessage response,
        HttpStatusCode expectedStatus,
        string expectedCode)
    {
        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);

        var rawBody = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(rawBody);
        var root = doc.RootElement;
        Assert.Equal((int)expectedStatus, root.GetProperty("status").GetInt32());
        Assert.Equal(expectedCode, root.GetProperty("code").GetString());
        Assert.DoesNotContain("System.", rawBody, StringComparison.Ordinal);
        Assert.DoesNotContain("Exception", rawBody, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FixedTenantContext(TenantId tenantId) : ITenantContext
    {
        public TenantId CurrentTenantId { get; } = tenantId;
    }
}
