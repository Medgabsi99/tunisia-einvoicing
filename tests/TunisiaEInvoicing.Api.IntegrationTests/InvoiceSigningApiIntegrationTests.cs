namespace TunisiaEInvoicing.Api.IntegrationTests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Serilog.Core;
using Serilog.Events;
using TunisiaEInvoicing.Api.Contracts.Invoices;
using TunisiaEInvoicing.Api.Endpoints;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Compliance.Teif.Contracts;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Domain;
using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Persistence;
using Xunit;

[Collection(ApiPostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed partial class InvoiceSigningApiIntegrationTests
{
    private const string PlaceholderNamespace = "urn:example:einvoicing:placeholder:v0";
    private const string XmlDsigNamespace = "http://www.w3.org/2000/09/xmldsig#";

    private readonly ApiPostgresFixture _fixture;

    public InvoiceSigningApiIntegrationTests(ApiPostgresFixture fixture)
    {
        _fixture = fixture;
    }

    [GeneratedRegex("^[A-Z0-9-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex SafeInvoiceNumberPattern();

    [Fact]
    public async Task FullFlowOverHttp_CreateIssueSignGetAndDownload_VerifiesSignatureAndMatchesDbBytes()
    {
        var (tenantId, adminEmail, password) = await SeedUserWithProfileAsync(UserRole.Admin);

        using var factory = _fixture.CreateApiFactory();
        var client = factory.CreateClient();
        var adminToken = await LoginAsync(client, adminEmail, password);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        // 1. Create draft with Idempotency-Key
        using var createReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices")
        {
            Content = JsonContent.Create(ValidDraftPayload())
        };
        createReq.Headers.TryAddWithoutValidation("Idempotency-Key", $"sign-flow-key-{Guid.NewGuid():N}"[..32]);
        var createResp = await client.SendAsync(createReq);
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var draft = await createResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.NotNull(draft);
        Assert.Null(draft.SignedAt);

        // 2. Issue draft
        var issueResp = await client.PostAsync($"/api/v1/invoices/{draft.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, issueResp.StatusCode);
        var issuedEtag = issueResp.Headers.ETag?.ToString();
        Assert.False(string.IsNullOrWhiteSpace(issuedEtag));
        var issued = await issueResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.NotNull(issued);
        Assert.Equal("Issued", issued.Status);
        Assert.Null(issued.SignedAt);
        Assert.Matches(SafeInvoiceNumberPattern(), issued.Number!);

        // 3. Sign issued invoice via POST /api/v1/invoices/{id}/sign
        var signResp = await client.PostAsync($"/api/v1/invoices/{draft.Id}/sign", null);
        Assert.Equal(HttpStatusCode.OK, signResp.StatusCode);
        var signedEtag = signResp.Headers.ETag?.ToString();
        Assert.False(string.IsNullOrWhiteSpace(signedEtag));
        Assert.NotEqual(issuedEtag, signedEtag);

        var signDto = await signResp.Content.ReadFromJsonAsync<SignInvoiceResponse>();
        Assert.NotNull(signDto);
        Assert.Equal(draft.Id, signDto.InvoiceId);
        Assert.Equal("Signed", signDto.Status);
        Assert.NotEqual(default, signDto.SignedAt);
        Assert.Equal(TimeSpan.Zero, signDto.SignedAt.Offset);
        Assert.Equal("Issuer", signDto.SignerKind);
        Assert.Matches("^[0-9A-Fa-f]{64}$", signDto.SignerCertificateThumbprint);

        // 4. GET invoice and list expose Signed status and matching signedAt
        var getResp = await client.GetAsync($"/api/v1/invoices/{draft.Id}");
        Assert.Equal(HttpStatusCode.OK, getResp.StatusCode);
        var fetched = await getResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.NotNull(fetched);
        Assert.Equal("Signed", fetched.Status);
        Assert.NotNull(fetched.SignedAt);
        Assert.True((signDto.SignedAt - fetched.SignedAt.Value).Duration() < TimeSpan.FromTicks(10));

        var listResp = await client.GetAsync($"/api/v1/invoices?status=Signed");
        Assert.Equal(HttpStatusCode.OK, listResp.StatusCode);
        var list = await listResp.Content.ReadFromJsonAsync<PagedResponse<InvoiceSummaryResponse>>();
        Assert.NotNull(list);
        var summaryItem = Assert.Single(list.Items, i => i.Id == draft.Id);
        Assert.NotNull(summaryItem.SignedAt);
        Assert.True((signDto.SignedAt - summaryItem.SignedAt.Value).Duration() < TimeSpan.FromTicks(10));

        // 5. GET signed-document: exact headers, verbatim DB bytes, valid XMLDSig signature
        var downloadResp = await client.GetAsync($"/api/v1/invoices/{draft.Id}/signed-document");
        Assert.Equal(HttpStatusCode.OK, downloadResp.StatusCode);
        AssertSignedDocumentHeaders(downloadResp, issued.Number!);

        var downloadedBytes = await downloadResp.Content.ReadAsByteArrayAsync();
        Assert.NotEmpty(downloadedBytes);

        // Verify downloaded XML against public IInvoiceSignatureVerifier resolved from host
        using (var scope = factory.Services.CreateScope())
        {
            var verifier = scope.ServiceProvider.GetRequiredService<IInvoiceSignatureVerifier>();
            var verification = verifier.Verify(downloadedBytes, signDto.SignerCertificateThumbprint);
            Assert.True(verification.IsValid, verification.Message);
        }

        // Verify namespace and exact Signature count == 1
        var xdoc = XDocument.Parse(Encoding.UTF8.GetString(downloadedBytes));
        Assert.NotNull(xdoc.Root);
        Assert.Equal(XNamespace.Get(PlaceholderNamespace) + "PlaceholderTeifInvoice", xdoc.Root.Name);
        var signatures = xdoc.Descendants(XNamespace.Get(XmlDsigNamespace) + "Signature").ToList();
        Assert.Single(signatures);

        // Compare byte-for-byte with PostgreSQL persisted bytes
        var dbBytes = await ReadSignedDocumentBytesFromDbAsync(draft.Id);
        Assert.Equal(dbBytes, downloadedBytes);

        // 6. Verify audit log records InvoiceSigned without XML/key leakage
        var auditResp = await client.GetAsync($"/api/v1/audit?entityType=Invoice&entityId={draft.Id}");
        Assert.Equal(HttpStatusCode.OK, auditResp.StatusCode);
        var auditPage = await auditResp.Content.ReadFromJsonAsync<PagedResponse<AuditLogItemResponse>>();
        Assert.NotNull(auditPage);
        var signedAudit = Assert.Single(auditPage.Items, a => a.Action == "InvoiceSigned");
        Assert.Contains(signDto.SignerCertificateThumbprint, signedAudit.Details!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PlaceholderTeifInvoice", signedAudit.Details!, StringComparison.OrdinalIgnoreCase);

        _ = tenantId;
    }

    [Fact]
    public async Task DownloadSignedDocument_ForSignedSubmittedRegisteredAndRejected_ReturnsOwnStoredBytes()
    {
        var (_, adminEmail, password) = await SeedUserWithProfileAsync(UserRole.Admin);

        using var factory = _fixture.CreateApiFactory();
        var client = factory.CreateClient();
        var token = await LoginAsync(client, adminEmail, password);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var invoices = new List<(Guid Id, string Number, byte[] Bytes)>();
        for (var i = 0; i < 4; i++)
        {
            var (id, number) = await CreateIssueAndSignAsync(client);
            var dbBytes = await ReadSignedDocumentBytesFromDbAsync(id);
            invoices.Add((id, number, dbBytes));
        }

        // Transition status via DB trigger-allowed lifecycle steps (Signed=3 -> Submitted=4 -> Registered=5 | Rejected=6)
        await UpdateStatusInDbAsync(invoices[1].Id, 4); // Submitted
        await UpdateStatusInDbAsync(invoices[2].Id, 4);
        await UpdateStatusInDbAsync(invoices[2].Id, 5); // Registered
        await UpdateStatusInDbAsync(invoices[3].Id, 4);
        await UpdateStatusInDbAsync(invoices[3].Id, 6); // Rejected

        foreach (var (id, number, expectedBytes) in invoices)
        {
            var resp = await client.GetAsync($"/api/v1/invoices/{id}/signed-document");
            Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
            AssertSignedDocumentHeaders(resp, number);
            var bodyBytes = await resp.Content.ReadAsByteArrayAsync();
            Assert.Equal(expectedBytes, bodyBytes);
        }
    }

    [Fact]
    public async Task CreditNoteOverHttp_IssueSignAndDownload_ContainsCreditNoteKindAndOriginalInvoiceNumber()
    {
        var (_, adminEmail, password) = await SeedUserWithProfileAsync(UserRole.Admin);

        using var factory = _fixture.CreateApiFactory();
        var client = factory.CreateClient();
        var token = await LoginAsync(client, adminEmail, password);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var (origId, origNumber) = await CreateAndIssueAsync(client);

        var cnCreateResp = await client.PostAsJsonAsync(
            $"/api/v1/invoices/{origId}/credit-notes",
            new
            {
                issueDate = "2026-05-12",
                lines = new[]
                {
                    new { description = "Credit Adjustment", quantity = 1m, unitPriceExclTax = 50m, vatRate = 0.19m }
                }
            });
        Assert.Equal(HttpStatusCode.Created, cnCreateResp.StatusCode);
        var cnDraft = await cnCreateResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.NotNull(cnDraft);

        var cnIssueResp = await client.PostAsync($"/api/v1/invoices/{cnDraft.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, cnIssueResp.StatusCode);
        var cnIssued = await cnIssueResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.NotNull(cnIssued);

        var cnSignResp = await client.PostAsync($"/api/v1/invoices/{cnDraft.Id}/sign", null);
        Assert.Equal(HttpStatusCode.OK, cnSignResp.StatusCode);
        var cnSignDto = await cnSignResp.Content.ReadFromJsonAsync<SignInvoiceResponse>();
        Assert.NotNull(cnSignDto);
        Assert.Equal("Signed", cnSignDto.Status);

        var cnDownloadResp = await client.GetAsync($"/api/v1/invoices/{cnDraft.Id}/signed-document");
        Assert.Equal(HttpStatusCode.OK, cnDownloadResp.StatusCode);
        AssertSignedDocumentHeaders(cnDownloadResp, cnIssued.Number!);

        var cnBytes = await cnDownloadResp.Content.ReadAsByteArrayAsync();
        using (var scope = factory.Services.CreateScope())
        {
            var verifier = scope.ServiceProvider.GetRequiredService<IInvoiceSignatureVerifier>();
            Assert.True(verifier.Verify(cnBytes, cnSignDto.SignerCertificateThumbprint).IsValid);
        }

        var ns = XNamespace.Get(PlaceholderNamespace);
        var xdoc = XDocument.Parse(Encoding.UTF8.GetString(cnBytes));
        var header = xdoc.Root!.Element(ns + "documentHeader");
        Assert.NotNull(header);
        Assert.Equal("CreditNote", header.Element(ns + "kind")?.Value);
        Assert.Equal(origNumber, header.Element(ns + "originalInvoiceNumber")?.Value);
    }

    [Fact]
    public async Task SignAndDownload_NegativeMatrix_EnforcesAuthRolesStatesBodyValidationAndTenantIsolation()
    {
        var (tenantA, adminAEmail, auditorAEmail, adminBEmail, password) = await SeedTwoTenantUsersAsync();

        using var factory = _fixture.CreateApiFactory();
        var anonClient = factory.CreateClient();
        var adminAClient = factory.CreateClient();
        var auditorAClient = factory.CreateClient();
        var adminBClient = factory.CreateClient();

        adminAClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(anonClient, adminAEmail, password));
        auditorAClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(anonClient, auditorAEmail, password));
        adminBClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(anonClient, adminBEmail, password));

        // Create a draft in Tenant A
        var createResp = await adminAClient.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload());
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var draft = await createResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.NotNull(draft);

        // Unauthenticated -> 401
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.PostAsync($"/api/v1/invoices/{draft.Id}/sign", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonClient.GetAsync($"/api/v1/invoices/{draft.Id}/signed-document")).StatusCode);

        // Auditor -> 403 on sign
        Assert.Equal(HttpStatusCode.Forbidden, (await auditorAClient.PostAsync($"/api/v1/invoices/{draft.Id}/sign", null)).StatusCode);

        // Draft download -> 409 invoice.not_signed
        var draftDownloadResp = await adminAClient.GetAsync($"/api/v1/invoices/{draft.Id}/signed-document");
        await AssertProblemDetailsAsync(draftDownloadResp, HttpStatusCode.Conflict, "invoice.not_signed");

        // Draft sign -> 409 invoice.not_issued
        var draftSignResp = await adminAClient.PostAsync($"/api/v1/invoices/{draft.Id}/sign", null);
        await AssertProblemDetailsAsync(draftSignResp, HttpStatusCode.Conflict, "invoice.not_issued");

        // Malformed / unknown id parity with /issue
        foreach (var badId in new[] { "not-a-guid", Guid.Empty.ToString() })
        {
            await AssertProblemDetailsAsync(await adminAClient.PostAsync($"/api/v1/invoices/{badId}/sign", null), HttpStatusCode.BadRequest, "request.invalid_id");
            await AssertProblemDetailsAsync(await adminAClient.GetAsync($"/api/v1/invoices/{badId}/signed-document"), HttpStatusCode.BadRequest, "request.invalid_id");
        }

        var missingId = Guid.NewGuid();
        await AssertProblemDetailsAsync(await adminAClient.PostAsync($"/api/v1/invoices/{missingId}/sign", null), HttpStatusCode.NotFound, "invoice.not_found");
        await AssertProblemDetailsAsync(await adminAClient.GetAsync($"/api/v1/invoices/{missingId}/signed-document"), HttpStatusCode.NotFound, "invoice.not_found");

        // Issue draft
        var issueResp = await adminAClient.PostAsync($"/api/v1/invoices/{draft.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, issueResp.StatusCode);

        // Issued download -> 409 invoice.not_signed
        await AssertProblemDetailsAsync(
            await adminAClient.GetAsync($"/api/v1/invoices/{draft.Id}/signed-document"),
            HttpStatusCode.Conflict,
            "invoice.not_signed");

        // Cross-tenant Admin B on Issued invoice: sign -> 404, download -> 404, Tenant A stays Issued
        await AssertProblemDetailsAsync(
            await adminBClient.PostAsync($"/api/v1/invoices/{draft.Id}/sign", null),
            HttpStatusCode.NotFound,
            "invoice.not_found");
        await AssertProblemDetailsAsync(
            await adminBClient.GetAsync($"/api/v1/invoices/{draft.Id}/signed-document"),
            HttpStatusCode.NotFound,
            "invoice.not_found");

        var tenantAStillIssued = await (await adminAClient.GetAsync($"/api/v1/invoices/{draft.Id}")).Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal("Issued", tenantAStillIssued!.Status);
        Assert.Null(await ReadSignedDocumentBytesOrNullFromDbAsync(draft.Id));

        // Body rejection mirroring /issue: unknown property 400, malformed JSON 400, oversized >64KiB 413
        using (var badBodyReq = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/invoices/{draft.Id}/sign")
        {
            Content = new StringContent("{\"unexpected\":true}", Encoding.UTF8, "application/json")
        })
        {
            await AssertProblemDetailsAsync(await adminAClient.SendAsync(badBodyReq), HttpStatusCode.BadRequest, "request.unknown_property");
        }

        using (var malformedBodyReq = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/invoices/{draft.Id}/sign")
        {
            Content = new StringContent("{bad", Encoding.UTF8, "application/json")
        })
        {
            await AssertProblemDetailsAsync(await adminAClient.SendAsync(malformedBodyReq), HttpStatusCode.BadRequest, "request.malformed_json");
        }

        using (var largeBodyReq = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/invoices/{draft.Id}/sign")
        {
            Content = new StringContent(new string(' ', 70_000), Encoding.UTF8, "application/json")
        })
        {
            await AssertProblemDetailsAsync(await adminAClient.SendAsync(largeBodyReq), HttpStatusCode.RequestEntityTooLarge, "request.payload_too_large");
        }

        // Sign once (with empty '{}' body AND Idempotency-Key ignored): 200
        var oneShotKey = $"ignore-idem-key-{Guid.NewGuid():N}"[..32];
        using (var firstSignReq = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/invoices/{draft.Id}/sign")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        })
        {
            firstSignReq.Headers.TryAddWithoutValidation("Idempotency-Key", oneShotKey);
            var firstSignResp = await adminAClient.SendAsync(firstSignReq);
            Assert.Equal(HttpStatusCode.OK, firstSignResp.StatusCode);
        }

        // Second sign (even with same Idempotency-Key) -> 409 invoice.not_issued
        using (var secondSignReq = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/invoices/{draft.Id}/sign"))
        {
            secondSignReq.Headers.TryAddWithoutValidation("Idempotency-Key", oneShotKey);
            var secondSignResp = await adminAClient.SendAsync(secondSignReq);
            await AssertProblemDetailsAsync(secondSignResp, HttpStatusCode.Conflict, "invoice.not_issued");
        }

        // Same-tenant Auditor downloads signed XML -> 200 with exact headers
        var auditorDownload = await auditorAClient.GetAsync($"/api/v1/invoices/{draft.Id}/signed-document");
        Assert.Equal(HttpStatusCode.OK, auditorDownload.StatusCode);
        AssertSignedDocumentHeaders(auditorDownload, tenantAStillIssued.Number!);

        // Cross-tenant Admin B still gets 404 after invoice is Signed
        await AssertProblemDetailsAsync(
            await adminBClient.GetAsync($"/api/v1/invoices/{draft.Id}/signed-document"),
            HttpStatusCode.NotFound,
            "invoice.not_found");

        _ = tenantA;
    }

    [Fact]
    public async Task ProductionHostWithoutPfx_PostSignReturns503KeyUnavailable_LeavesIssuedAndWritesFailureAudit()
    {
        var (_, adminEmail, password) = await SeedUserWithProfileAsync(UserRole.Admin);

        using var rsa = RSA.Create(2048);
        var privateKeyPem = rsa.ExportRSAPrivateKeyPem();

        using var factory = _fixture.CreateApiFactory(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", privateKeyPem);
        });

        var client = factory.CreateClient();
        var token = await LoginAsync(client, adminEmail, password);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var (invoiceId, _) = await CreateAndIssueAsync(client);

        var signResp = await client.PostAsync($"/api/v1/invoices/{invoiceId}/sign", null);
        var body = await AssertProblemDetailsAsync(signResp, HttpStatusCode.ServiceUnavailable, "signing.key_unavailable");

        Assert.DoesNotContain(".pfx", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PfxPath", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PfxPassword", body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("StackTrace", body, StringComparison.OrdinalIgnoreCase);

        // Invoice must remain Issued without signed bytes
        var detail = await (await client.GetAsync($"/api/v1/invoices/{invoiceId}")).Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal("Issued", detail!.Status);
        Assert.Null(detail.SignedAt);
        Assert.Null(await ReadSignedDocumentBytesOrNullFromDbAsync(invoiceId));

        // Failure audit must record InvoiceSigningFailed with code only
        var auditPage = await (await client.GetAsync($"/api/v1/audit?entityType=Invoice&entityId={invoiceId}"))
            .Content.ReadFromJsonAsync<PagedResponse<AuditLogItemResponse>>();
        var failedAudit = Assert.Single(auditPage!.Items, a => a.Action == "InvoiceSigningFailed");
        Assert.Contains("signing.key_unavailable", failedAudit.Details!, StringComparison.Ordinal);
        Assert.DoesNotContain(".pfx", failedAudit.Details!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Exception", failedAudit.Details!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ConcurrentPostSign_EightParallelCallsOnSameIssuedInvoice_ExactlyOneSucceedsAndSevenReturn409()
    {
        var (_, adminEmail, password) = await SeedUserWithProfileAsync(UserRole.Admin);

        using var factory = _fixture.CreateApiFactory();
        var client = factory.CreateClient();
        var token = await LoginAsync(client, adminEmail, password);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var (invoiceId, _) = await CreateAndIssueAsync(client);

        var tasks = Enumerable.Range(0, 8)
            .Select(async _ =>
            {
                using var c = factory.CreateClient();
                c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
                return await c.PostAsync($"/api/v1/invoices/{invoiceId}/sign", null);
            })
            .ToArray();

        var responses = await Task.WhenAll(tasks);
        var successes = responses.Where(r => r.StatusCode == HttpStatusCode.OK).ToList();
        var conflicts = responses.Where(r => r.StatusCode == HttpStatusCode.Conflict).ToList();

        Assert.Single(successes);
        Assert.Equal(7, conflicts.Count);

        var signDto = await successes[0].Content.ReadFromJsonAsync<SignInvoiceResponse>();
        Assert.NotNull(signDto);

        foreach (var conflict in conflicts)
        {
            await AssertProblemDetailsAsync(conflict, HttpStatusCode.Conflict, "invoice.not_issued");
        }

        var dbBytes = await ReadSignedDocumentBytesFromDbAsync(invoiceId);
        using var scope = factory.Services.CreateScope();
        var verifier = scope.ServiceProvider.GetRequiredService<IInvoiceSignatureVerifier>();
        Assert.True(verifier.Verify(dbBytes, signDto.SignerCertificateThumbprint).IsValid);
    }

    [Fact]
    public async Task PostSign_WhenPostSignEtagReadThrowsOrReturnsNull_StillReturns200WithoutEtagAndCommitsSignedState()
    {
        var (tenantId, adminEmail, password) = await SeedUserWithProfileAsync(UserRole.Admin);
        var sink = new InMemoryLogSink();
        var interceptorState = new PostSignEtagInterceptorState();

        using var factory = _fixture.CreateApiFactory(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILogEventSink>(sink);
                services.AddSingleton(interceptorState);

                var descriptor = services.LastOrDefault(d => d.ServiceType == typeof(IInvoiceApplicationService));
                Assert.NotNull(descriptor);
                Assert.NotNull(descriptor!.ImplementationType);

                services.Remove(descriptor);
                services.Add(new ServiceDescriptor(descriptor.ImplementationType, descriptor.ImplementationType, descriptor.Lifetime));
                services.AddScoped<IInvoiceApplicationService>(sp =>
                    new PostSignEtagInterceptingInvoiceService(
                        (IInvoiceApplicationService)sp.GetRequiredService(descriptor.ImplementationType),
                        interceptorState));
            });
        });

        var client = factory.CreateClient();
        var token = await LoginAsync(client, adminEmail, password);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        // Case 1: GetByIdAsync throws after issue, before sign
        var (invoiceId1, _) = await CreateAndIssueAsync(client);
        interceptorState.ThrowOnGetById = true;

        var signResp1 = await client.PostAsync($"/api/v1/invoices/{invoiceId1}/sign", null);
        Assert.Equal(HttpStatusCode.OK, signResp1.StatusCode);
        Assert.Null(signResp1.Headers.ETag);
        Assert.False(signResp1.Headers.Contains("ETag"));

        var signDto1 = await signResp1.Content.ReadFromJsonAsync<SignInvoiceResponse>();
        Assert.NotNull(signDto1);
        Assert.Equal(invoiceId1, signDto1.InvoiceId);
        Assert.Equal("Signed", signDto1.Status);
        Assert.Equal("Issuer", signDto1.SignerKind);
        Assert.Matches("^[0-9A-Fa-f]{64}$", signDto1.SignerCertificateThumbprint);

        interceptorState.ThrowOnGetById = false;

        Assert.Equal(3, await ReadInvoiceStatusFromDbAsync(invoiceId1));
        var dbBytes1 = await ReadSignedDocumentBytesFromDbAsync(invoiceId1);
        using (var scope = factory.Services.CreateScope())
        {
            var verifier = scope.ServiceProvider.GetRequiredService<IInvoiceSignatureVerifier>();
            Assert.True(verifier.Verify(dbBytes1, signDto1.SignerCertificateThumbprint).IsValid);
        }

        // Second sign fails with 409 invoice.not_issued
        var resignResp1 = await client.PostAsync($"/api/v1/invoices/{invoiceId1}/sign", null);
        await AssertProblemDetailsAsync(resignResp1, HttpStatusCode.Conflict, "invoice.not_issued");

        // Logs must record Warning with invoice id, tenant id, and exception TYPE — never the exception message
        Assert.Contains(
            sink.Events,
            e => e.Level == LogEventLevel.Warning
                 && e.RenderMessage(CultureInfo.InvariantCulture).Contains(invoiceId1.ToString("D"), StringComparison.OrdinalIgnoreCase)
                 && e.RenderMessage(CultureInfo.InvariantCulture).Contains(tenantId.Value.ToString("D"), StringComparison.OrdinalIgnoreCase)
                 && e.RenderMessage(CultureInfo.InvariantCulture).Contains("System.InvalidOperationException", StringComparison.Ordinal));

        foreach (var logEvent in sink.Events)
        {
            var msg = logEvent.RenderMessage(CultureInfo.InvariantCulture);
            Assert.DoesNotContain(interceptorState.ExceptionMessage, msg, StringComparison.OrdinalIgnoreCase);
            foreach (var prop in logEvent.Properties.Values)
            {
                Assert.DoesNotContain(interceptorState.ExceptionMessage, prop.ToString(), StringComparison.OrdinalIgnoreCase);
            }
        }

        // Case 2: GetByIdAsync returns null after issue, before sign
        var (invoiceId2, _) = await CreateAndIssueAsync(client);
        interceptorState.ReturnNullOnGetById = true;

        var signResp2 = await client.PostAsync($"/api/v1/invoices/{invoiceId2}/sign", null);
        Assert.Equal(HttpStatusCode.OK, signResp2.StatusCode);
        Assert.Null(signResp2.Headers.ETag);
        Assert.False(signResp2.Headers.Contains("ETag"));

        var signDto2 = await signResp2.Content.ReadFromJsonAsync<SignInvoiceResponse>();
        Assert.NotNull(signDto2);
        Assert.Equal(invoiceId2, signDto2.InvoiceId);
        Assert.Equal("Signed", signDto2.Status);

        interceptorState.ReturnNullOnGetById = false;

        Assert.Equal(3, await ReadInvoiceStatusFromDbAsync(invoiceId2));
        var dbBytes2 = await ReadSignedDocumentBytesFromDbAsync(invoiceId2);
        using (var scope = factory.Services.CreateScope())
        {
            var verifier = scope.ServiceProvider.GetRequiredService<IInvoiceSignatureVerifier>();
            Assert.True(verifier.Verify(dbBytes2, signDto2.SignerCertificateThumbprint).IsValid);
        }

        var resignResp2 = await client.PostAsync($"/api/v1/invoices/{invoiceId2}/sign", null);
        await AssertProblemDetailsAsync(resignResp2, HttpStatusCode.Conflict, "invoice.not_issued");

        Assert.Contains(
            sink.Events,
            e => e.Level == LogEventLevel.Warning
                 && e.RenderMessage(CultureInfo.InvariantCulture).Contains(invoiceId2.ToString("D"), StringComparison.OrdinalIgnoreCase)
                 && e.RenderMessage(CultureInfo.InvariantCulture).Contains(tenantId.Value.ToString("D"), StringComparison.OrdinalIgnoreCase));
    }

    private async Task<(TenantId TenantId, string Email, string Password)> SeedUserWithProfileAsync(UserRole role)
    {
        var tenantId = TenantId.New();
        var hasher = new PasswordHasher<User>();
        const string password = "StrongSignP@ss#2026!";
        var email = $"sign-{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@tenant.tn";

        await using var db = _fixture.CreateIdentityContext();
        db.Users.Add(new User(Guid.NewGuid(), tenantId, email, hasher.HashPassword(null!, password), role, DateTimeOffset.UtcNow, true));
        await db.SaveChangesAsync();

        await using var invDb = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId));
        invDb.TenantProfiles.Add(new TenantProfile(tenantId, "Tenant Signing SARL", "1234567/A/A/M/000", "10 Avenue Habib Bourguiba, Tunis", DateTimeOffset.UtcNow));
        await invDb.SaveChangesAsync();

        return (tenantId, email, password);
    }

    private async Task<(TenantId TenantA, string AdminA, string AuditorA, string AdminB, string Password)> SeedTwoTenantUsersAsync()
    {
        var tenantA = TenantId.New();
        var tenantB = TenantId.New();
        var hasher = new PasswordHasher<User>();
        const string password = "StrongSignMultiP@ss#2026!";

        var adminA = $"sign-adm-a-{Guid.NewGuid():N}@a.tn";
        var auditorA = $"sign-aud-a-{Guid.NewGuid():N}@a.tn";
        var adminB = $"sign-adm-b-{Guid.NewGuid():N}@b.tn";
        var now = DateTimeOffset.UtcNow;

        await using var db = _fixture.CreateIdentityContext();
        db.Users.AddRange(
            new User(Guid.NewGuid(), tenantA, adminA, hasher.HashPassword(null!, password), UserRole.Admin, now, true),
            new User(Guid.NewGuid(), tenantA, auditorA, hasher.HashPassword(null!, password), UserRole.Auditor, now, true),
            new User(Guid.NewGuid(), tenantB, adminB, hasher.HashPassword(null!, password), UserRole.Admin, now, true));
        await db.SaveChangesAsync();

        await using var invDbA = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantA));
        invDbA.TenantProfiles.Add(new TenantProfile(tenantA, "Tenant A SARL", "1234567/A/A/M/000", "Tunis A", now));
        await invDbA.SaveChangesAsync();

        await using var invDbB = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantB));
        invDbB.TenantProfiles.Add(new TenantProfile(tenantB, "Tenant B SARL", "2234567/B/B/M/000", "Tunis B", now));
        await invDbB.SaveChangesAsync();

        return (tenantA, adminA, auditorA, adminB, password);
    }

    private static async Task<string> LoginAsync(HttpClient client, string email, string password)
    {
        var resp = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, password));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var login = await resp.Content.ReadFromJsonAsync<LoginResponse>();
        Assert.NotNull(login);
        return login.AccessToken;
    }

    private static async Task<(Guid Id, string Number)> CreateAndIssueAsync(HttpClient client)
    {
        var createResp = await client.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload());
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var draft = await createResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        var issueResp = await client.PostAsync($"/api/v1/invoices/{draft!.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, issueResp.StatusCode);
        var issued = await issueResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        return (issued!.Id, issued.Number!);
    }

    private static async Task<(Guid Id, string Number)> CreateIssueAndSignAsync(HttpClient client)
    {
        var (id, number) = await CreateAndIssueAsync(client);
        var signResp = await client.PostAsync($"/api/v1/invoices/{id}/sign", null);
        Assert.Equal(HttpStatusCode.OK, signResp.StatusCode);
        return (id, number);
    }

    private async Task<byte[]> ReadSignedDocumentBytesFromDbAsync(Guid invoiceId)
    {
        var bytes = await ReadSignedDocumentBytesOrNullFromDbAsync(invoiceId);
        Assert.NotNull(bytes);
        return bytes;
    }

    private async Task<byte[]?> ReadSignedDocumentBytesOrNullFromDbAsync(Guid invoiceId)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT signed_document_bytes FROM invoicing.invoices WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", invoiceId);
        var result = await cmd.ExecuteScalarAsync();
        return result is DBNull or null ? null : (byte[])result;
    }

    private async Task UpdateStatusInDbAsync(Guid invoiceId, int status)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        var sql = status switch
        {
            4 => "UPDATE invoicing.invoices SET status = 4, submitted_at = COALESCE(submitted_at, NOW()) WHERE id = @id",
            5 => "UPDATE invoicing.invoices SET status = 5, ttn_reference = @ttnRef, ttn_countersigned_bytes = @ttnBytes, seal_payload = @seal, registered_at = NOW() WHERE id = @id",
            6 => "UPDATE invoicing.invoices SET status = 6, rejected_at = NOW(), rejection_reason = 'Simulated TTN rejection' WHERE id = @id",
            _ => throw new ArgumentOutOfRangeException(nameof(status))
        };
        await using var cmd = new NpgsqlCommand(sql, conn);
        cmd.Parameters.AddWithValue("id", invoiceId);
        if (status == 5)
        {
            cmd.Parameters.AddWithValue("ttnRef", $"TTN-TEST-{invoiceId:N}"[..24]);
            cmd.Parameters.AddWithValue("ttnBytes", Encoding.UTF8.GetBytes("<ttn-countersigned/>"));
            cmd.Parameters.AddWithValue("seal", Encoding.UTF8.GetBytes("{\"seal\":\"stub\"}"));
        }
        var affected = await cmd.ExecuteNonQueryAsync();
        Assert.Equal(1, affected);
    }

    private static void AssertSignedDocumentHeaders(HttpResponseMessage response, string expectedInvoiceNumber)
    {
        Assert.Equal("application/xml; charset=utf-8", response.Content.Headers.ContentType?.ToString());

        Assert.NotNull(response.Content.Headers.ContentDisposition);
        Assert.Equal("attachment", response.Content.Headers.ContentDisposition.DispositionType);
        Assert.Equal($"{expectedInvoiceNumber}.xml", response.Content.Headers.ContentDisposition.FileName?.Trim('"'));
        Assert.Matches(SafeInvoiceNumberPattern(), expectedInvoiceNumber);

        Assert.True(response.Headers.TryGetValues("Cache-Control", out var cacheValues));
        Assert.Equal("no-store", string.Join(", ", cacheValues));

        Assert.True(response.Headers.TryGetValues("X-Content-Type-Options", out var nosniffValues));
        Assert.Equal("nosniff", string.Join(", ", nosniffValues));

        Assert.True(response.Headers.TryGetValues("X-Document-Profile", out var profileValues));
        Assert.Equal("placeholder-v0; interim-xmldsig", string.Join(", ", profileValues));

        Assert.False(response.Headers.TryGetValues("ETag", out _));
    }

    private static async Task<string> AssertProblemDetailsAsync(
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

        return rawBody;
    }

    private static object ValidDraftPayload() => new
    {
        issueDate = "2026-05-10",
        customer = new
        {
            name = "Acme Signing Client SARL",
            address = "10 Rue de Carthage, Tunis",
            matriculeFiscal = "7654321/B/B/M/000"
        },
        lines = new[]
        {
            new
            {
                description = "Platform License",
                quantity = 2m,
                unitPriceExclTax = 150m,
                vatRate = 0.19m
            }
        }
    };

    private sealed class FixedTenantContext(TenantId tenantId) : ITenantContext
    {
        public TenantId CurrentTenantId { get; } = tenantId;
    }

    private sealed class InMemoryLogSink : ILogEventSink
    {
        public ConcurrentBag<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private sealed class PostSignEtagInterceptorState
    {
        public bool ThrowOnGetById { get; set; }
        public bool ReturnNullOnGetById { get; set; }
        public string ExceptionMessage { get; } = "SENSITIVE_ETAG_READ_FAILURE_MARKER_DO_NOT_LOG_9911";
    }

    private sealed class PostSignEtagInterceptingInvoiceService(
        IInvoiceApplicationService inner,
        PostSignEtagInterceptorState state) : IInvoiceApplicationService
    {
        public Task<IdempotentCreateResult> CreateDraftAsync(CreateDraftInvoiceCommand command, CancellationToken cancellationToken = default)
            => inner.CreateDraftAsync(command, cancellationToken);

        public Task<InvoiceDetailContractDto?> GetByIdAsync(Guid invoiceId, CancellationToken cancellationToken = default)
        {
            if (state.ThrowOnGetById)
            {
                throw new InvalidOperationException(state.ExceptionMessage);
            }

            if (state.ReturnNullOnGetById)
            {
                return Task.FromResult<InvoiceDetailContractDto?>(null);
            }

            return inner.GetByIdAsync(invoiceId, cancellationToken);
        }

        public Task<SignedDocumentDownloadContractDto?> GetSignedDocumentAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => inner.GetSignedDocumentAsync(invoiceId, cancellationToken);

        public Task<InvoicePageContractDto> ListAsync(InvoiceListQuery query, CancellationToken cancellationToken = default)
            => inner.ListAsync(query, cancellationToken);

        public Task<InvoiceDetailContractDto?> ReplaceDraftAsync(ReplaceDraftInvoiceCommand command, CancellationToken cancellationToken = default)
            => inner.ReplaceDraftAsync(command, cancellationToken);

        public Task<IdempotentCreateResult?> CreateCreditNoteDraftAsync(CreateCreditNoteDraftCommand command, CancellationToken cancellationToken = default)
            => inner.CreateCreditNoteDraftAsync(command, cancellationToken);
    }

    private async Task<int> ReadInvoiceStatusFromDbAsync(Guid invoiceId)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("SELECT status FROM invoicing.invoices WHERE id = @id", conn);
        cmd.Parameters.AddWithValue("id", invoiceId);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
    }
}
