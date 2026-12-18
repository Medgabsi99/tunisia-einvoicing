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
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Serilog.Core;
using Serilog.Events;
using TunisiaEInvoicing.Api.Contracts.Invoices;
using TunisiaEInvoicing.Api.Endpoints;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Domain;
using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Persistence;
using Xunit;

/// <summary>
/// HTTP integration tests for Phase 7 Part B submission endpoints:
/// - POST /api/v1/invoices/{id}/submit
/// - GET /api/v1/invoices/{id}/submission
/// - GET /api/v1/invoices/{id}/registration-receipt
/// Plus additive submission/registration summary/detail DTO projections.
///
/// NOTE (Rule R7): Shared API integration factories disable the background SubmissionWorker
/// ("Submission:Worker:Enabled" = "false") so background polling never races HTTP tests.
/// Post-enqueue worker outcomes (Succeeded/Registered, Rejected, DeadLettered) are therefore
/// simulated deterministically via IInvoiceSubmissionStateService + submission.submissions SQL
/// updates (the end-to-end live worker + mock gateway loop is exercised by Submission.IntegrationTests
/// and the Docker Compose smoke test).
/// </summary>
[Collection(ApiPostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class InvoiceSubmissionApiIntegrationTests
{
    private readonly ApiPostgresFixture _fixture;

    public InvoiceSubmissionApiIntegrationTests(ApiPostgresFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task PostSubmit_AuthValidationPreconditionsConflictAndTenantIsolation_BehavesStrictly()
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

        // 1. Unauthenticated -> 401; invalid id -> 400 request.invalid_id; Auditor -> 403
        Assert.Equal(HttpStatusCode.Unauthorized, (await unauthClient.PostAsync($"/api/v1/invoices/{Guid.NewGuid()}/submit", null)).StatusCode);

        var invalidIdResp = await clientAdminA.PostAsync("/api/v1/invoices/not-a-guid/submit", null);
        await AssertProblemDetailsAsync(invalidIdResp, HttpStatusCode.BadRequest, "request.invalid_id");

        var missingResp = await clientAdminA.PostAsync($"/api/v1/invoices/{Guid.NewGuid()}/submit", null);
        await AssertProblemDetailsAsync(missingResp, HttpStatusCode.NotFound, "invoice.not_found");

        // 2. Strict JSON body validation on optional empty body (unknown property, malformed JSON, > 64 KiB)
        var (draftId, _, _) = await CreateSignedInvoiceAsync(clientAdminA);

        var unknownPropResp = await clientAdminA.PostAsync(
            $"/api/v1/invoices/{draftId}/submit",
            new StringContent("{\"unexpected\":true}", Encoding.UTF8, "application/json"));
        await AssertProblemDetailsAsync(unknownPropResp, HttpStatusCode.BadRequest, "request.unknown_property");

        var malformedJsonResp = await clientAdminA.PostAsync(
            $"/api/v1/invoices/{draftId}/submit",
            new StringContent("{broken-json", Encoding.UTF8, "application/json"));
        await AssertProblemDetailsAsync(malformedJsonResp, HttpStatusCode.BadRequest, "request.malformed_json");

        var oversizedPayload = "{\"pad\":\"" + new string('a', 70_000) + "\"}";
        var oversizedResp = await clientAdminA.PostAsync(
            $"/api/v1/invoices/{draftId}/submit",
            new StringContent(oversizedPayload, Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, oversizedResp.StatusCode);

        // 3. Draft / Issued cannot be submitted -> 409 submission.not_signed
        var createDraftResp = await clientAdminA.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload());
        Assert.Equal(HttpStatusCode.Created, createDraftResp.StatusCode);
        var pureDraft = (await createDraftResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>())!;
        await AssertProblemDetailsAsync(await clientAdminA.PostAsync($"/api/v1/invoices/{pureDraft.Id}/submit", null), HttpStatusCode.Conflict, "submission.not_signed");

        var issueOnlyResp = await clientAdminA.PostAsync($"/api/v1/invoices/{pureDraft.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, issueOnlyResp.StatusCode);
        await AssertProblemDetailsAsync(await clientAdminA.PostAsync($"/api/v1/invoices/{pureDraft.Id}/submit", null), HttpStatusCode.Conflict, "submission.not_signed");

        // 4. Auditor forbidden (403) even on valid Signed invoice
        var auditorResp = await clientAuditorA.PostAsync($"/api/v1/invoices/{draftId}/submit", null);
        Assert.Equal(HttpStatusCode.Forbidden, auditorResp.StatusCode);

        // 5. Cross-tenant Admin B gets identical 404 invoice.not_found
        var crossTenantResp = await clientAdminB.PostAsync($"/api/v1/invoices/{draftId}/submit", null);
        await AssertProblemDetailsAsync(crossTenantResp, HttpStatusCode.NotFound, "invoice.not_found");

        // 6. Happy path POST /submit on Signed invoice with optional empty {} body -> 202 Accepted + Location + ETag
        var signEtagResp = await clientAdminA.GetAsync($"/api/v1/invoices/{draftId}");
        var signedEtag = signEtagResp.Headers.ETag?.ToString();

        var submitResp = await clientAdminA.PostAsync(
            $"/api/v1/invoices/{draftId}/submit",
            new StringContent("{}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.Accepted, submitResp.StatusCode);
        Assert.Equal($"/api/v1/invoices/{draftId}/submission", submitResp.Headers.Location?.ToString());

        var submittedEtag = submitResp.Headers.ETag?.ToString();
        Assert.False(string.IsNullOrWhiteSpace(submittedEtag));
        Assert.NotEqual(signedEtag, submittedEtag);

        var submitBody = await submitResp.Content.ReadFromJsonAsync<SubmitInvoiceResponse>();
        Assert.NotNull(submitBody);
        Assert.Equal(draftId, submitBody!.InvoiceId);
        Assert.NotEqual(Guid.Empty, submitBody.SubmissionId);
        Assert.Equal("Submitted", submitBody.Status);
        Assert.Equal("Pending", submitBody.SubmissionState);
        Assert.Equal(TimeSpan.Zero, submitBody.QueuedAt.Offset);

        // 7. Repeat POST /submit (even with an Idempotency-Key header) -> 409 submission.already_submitted (no replay)
        using var repeatReq = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/invoices/{draftId}/submit");
        repeatReq.Headers.TryAddWithoutValidation("Idempotency-Key", "submit-repeat-idemp-key-0001");
        var repeatResp = await clientAdminA.SendAsync(repeatReq);
        await AssertProblemDetailsAsync(repeatResp, HttpStatusCode.Conflict, "submission.already_submitted");

        // 8. Verify DB state + InvoiceSubmissionQueued audit entry for tenantA
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using (var invCmd = new NpgsqlCommand("SELECT status, submitted_at FROM invoicing.invoices WHERE id = @id AND tenant_id = @t", conn))
        {
            invCmd.Parameters.AddWithValue("id", draftId);
            invCmd.Parameters.AddWithValue("t", tenantA.Value);
            await using var r = await invCmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal((short)4, r.GetInt16(0));
            Assert.False(r.IsDBNull(1));
        }

        await using (var auditCmd = new NpgsqlCommand("SELECT COUNT(*) FROM audit.audit_logs WHERE tenant_id = @t AND entity_id = @id AND action = 'InvoiceSubmissionQueued'", conn))
        {
            auditCmd.Parameters.AddWithValue("t", tenantA.Value);
            auditCmd.Parameters.AddWithValue("id", draftId.ToString());
            Assert.Equal(1L, Convert.ToInt64(await auditCmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public async Task PostSubmit_WhenPostCommitEtagLookupFailsOrReturnsNull_StillReturns202AndLogsWarningWithIdsAndTypeOnly()
    {
        var (tenantId, adminEmail, password) = await SeedUserWithProfileAsync(UserRole.Admin);
        var sink = new InMemoryLogSink();
        var interceptorState = new PostSubmitEtagInterceptorState();

        using var factory = _fixture.CreateApiFactory(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILogEventSink>(sink);
                var descriptor = services.Single(d => d.ServiceType == typeof(IInvoiceApplicationService));
                services.Remove(descriptor);
                services.AddScoped<IInvoiceApplicationService>(sp =>
                {
                    var inner = (IInvoiceApplicationService)ActivatorUtilities.CreateInstance(
                        sp,
                        descriptor.ImplementationType!);
                    return new PostSubmitEtagInterceptingInvoiceService(inner, interceptorState);
                });
            });
        });

        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, adminEmail, password));

        // Case 1: GetByIdAsync throws after EnqueueAsync commits
        var (invoiceId1, _, _) = await CreateSignedInvoiceAsync(client);
        interceptorState.ThrowOnGetById = true;

        var resp1 = await client.PostAsync($"/api/v1/invoices/{invoiceId1}/submit", null);
        Assert.Equal(HttpStatusCode.Accepted, resp1.StatusCode);
        Assert.Equal($"/api/v1/invoices/{invoiceId1}/submission", resp1.Headers.Location?.ToString());
        Assert.False(resp1.Headers.Contains("ETag"));

        var body1 = await resp1.Content.ReadFromJsonAsync<SubmitInvoiceResponse>();
        Assert.NotNull(body1);
        Assert.Equal("Submitted", body1!.Status);
        Assert.Equal("Pending", body1.SubmissionState);

        interceptorState.ThrowOnGetById = false;

        // Repeat confirms commit persisted
        await AssertProblemDetailsAsync(await client.PostAsync($"/api/v1/invoices/{invoiceId1}/submit", null), HttpStatusCode.Conflict, "submission.already_submitted");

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

        // Case 2: GetByIdAsync returns null after EnqueueAsync commits
        var (invoiceId2, _, _) = await CreateSignedInvoiceAsync(client);
        interceptorState.ReturnNullOnGetById = true;

        var resp2 = await client.PostAsync($"/api/v1/invoices/{invoiceId2}/submit", null);
        Assert.Equal(HttpStatusCode.Accepted, resp2.StatusCode);
        Assert.False(resp2.Headers.Contains("ETag"));

        interceptorState.ReturnNullOnGetById = false;
        Assert.Contains(
            sink.Events,
            e => e.Level == LogEventLevel.Warning
                 && e.RenderMessage(CultureInfo.InvariantCulture).Contains(invoiceId2.ToString("D"), StringComparison.OrdinalIgnoreCase)
                 && e.RenderMessage(CultureInfo.InvariantCulture).Contains(tenantId.Value.ToString("D"), StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task GetSubmission_GetReceipt_AndAdditiveInvoiceDtos_ReflectPendingRegisteredRejectedAndDeadLetteredStates()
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

        // 0. Unauth, invalid GUID, missing -> 401 / 400 / 404
        Assert.Equal(HttpStatusCode.Unauthorized, (await unauthClient.GetAsync($"/api/v1/invoices/{Guid.NewGuid()}/submission")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await unauthClient.GetAsync($"/api/v1/invoices/{Guid.NewGuid()}/registration-receipt")).StatusCode);

        await AssertProblemDetailsAsync(await clientAdminA.GetAsync("/api/v1/invoices/bad-guid/submission"), HttpStatusCode.BadRequest, "request.invalid_id");
        await AssertProblemDetailsAsync(await clientAdminA.GetAsync("/api/v1/invoices/bad-guid/registration-receipt"), HttpStatusCode.BadRequest, "request.invalid_id");

        await AssertProblemDetailsAsync(await clientAdminA.GetAsync($"/api/v1/invoices/{Guid.NewGuid()}/submission"), HttpStatusCode.NotFound, "submission.not_found");
        await AssertProblemDetailsAsync(await clientAdminA.GetAsync($"/api/v1/invoices/{Guid.NewGuid()}/registration-receipt"), HttpStatusCode.NotFound, "invoice.not_found");

        // 1. Pre-Registered states (Draft, Issued, Signed) return 409 invoice.not_registered on /registration-receipt
        var draftCreate = await clientAdminA.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload());
        var draftId = (await draftCreate.Content.ReadFromJsonAsync<InvoiceDetailResponse>())!.Id;
        await AssertProblemDetailsAsync(await clientAdminA.GetAsync($"/api/v1/invoices/{draftId}/registration-receipt"), HttpStatusCode.Conflict, "invoice.not_registered");

        await clientAdminA.PostAsync($"/api/v1/invoices/{draftId}/issue", null);
        await AssertProblemDetailsAsync(await clientAdminA.GetAsync($"/api/v1/invoices/{draftId}/registration-receipt"), HttpStatusCode.Conflict, "invoice.not_registered");

        await clientAdminA.PostAsync($"/api/v1/invoices/{draftId}/sign", null);
        await AssertProblemDetailsAsync(await clientAdminA.GetAsync($"/api/v1/invoices/{draftId}/registration-receipt"), HttpStatusCode.Conflict, "invoice.not_registered");

        // 2. Pending state after POST /submit
        var (invRegId, _, docBytesReg) = await CreateSignedInvoiceAsync(clientAdminA);
        var submitRegResp = await clientAdminA.PostAsync($"/api/v1/invoices/{invRegId}/submit", null);
        Assert.Equal(HttpStatusCode.Accepted, submitRegResp.StatusCode);
        var submitRegBody = (await submitRegResp.Content.ReadFromJsonAsync<SubmitInvoiceResponse>())!;

        // Submitted invoice still returns 409 invoice.not_registered
        await AssertProblemDetailsAsync(await clientAdminA.GetAsync($"/api/v1/invoices/{invRegId}/registration-receipt"), HttpStatusCode.Conflict, "invoice.not_registered");

        // Cross-tenant Admin B gets identical 404 on both /submission and /registration-receipt
        await AssertProblemDetailsAsync(await clientAdminB.GetAsync($"/api/v1/invoices/{invRegId}/submission"), HttpStatusCode.NotFound, "submission.not_found");
        await AssertProblemDetailsAsync(await clientAdminB.GetAsync($"/api/v1/invoices/{invRegId}/registration-receipt"), HttpStatusCode.NotFound, "invoice.not_found");

        // Auditor reads Pending status (nextAttemptAt present when Pending; nullable reg/rej fields null)
        var pendingStatusResp = await clientAuditorA.GetAsync($"/api/v1/invoices/{invRegId}/submission");
        Assert.Equal(HttpStatusCode.OK, pendingStatusResp.StatusCode);
        Assert.Equal("no-store", pendingStatusResp.Headers.CacheControl?.ToString());
        var pendingStatus = (await pendingStatusResp.Content.ReadFromJsonAsync<SubmissionStatusResponse>())!;
        Assert.Equal(invRegId, pendingStatus.InvoiceId);
        Assert.Equal(submitRegBody.SubmissionId, pendingStatus.SubmissionId);
        Assert.Equal("Pending", pendingStatus.State);
        Assert.NotNull(pendingStatus.NextAttemptAt);
        Assert.Null(pendingStatus.RegistrationReference);
        Assert.Null(pendingStatus.RegisteredAt);
        Assert.Null(pendingStatus.RejectionCode);

        // 3. Simulate worker Succeeded + Registered via Invoicing state service + submission row update
        var regRef = $"MOCK-{Guid.NewGuid():N}"[..21].ToUpperInvariant();
        var docSha = Convert.ToHexStringLower(SHA256.HashData(docBytesReg));
        var regAt = DateTimeOffset.UtcNow;
        var compactReceipt = "eyJhbGciOiJSUzI1NiIsInR5cCI6Im1vY2stdHRuLXJlY2VpcHQrdjAiLCJraWQiOiJtb2NrLWsxIn0.eyJNT0NLIjoxfQ.MOCKSIGNATURE";

        using (var scope = factory.Services.CreateScope())
        {
            var bgTenant = scope.ServiceProvider.GetRequiredService<BackgroundTenantContext>();
            bgTenant.SetTenant(tenantA);
            try
            {
                var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
                var stateSvc = scope.ServiceProvider.GetRequiredService<IInvoiceSubmissionStateService>();
                await uow.BeginTransactionAsync();
                await stateSvc.MarkRegisteredAsync(new RegisterInvoiceReceiptCommand(
                    invRegId, regRef, docSha, regAt, compactReceipt, "mock-k1"));
                await uow.CommitAsync();
            }
            finally
            {
                bgTenant.Clear();
            }
        }

        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            // Intentionally keep next_attempt_at populated in DB to prove endpoint omits nextAttemptAt when non-Pending.
            await using var cmd = new NpgsqlCommand(
                "UPDATE submission.submissions SET state = 3, attempt_count = 1, last_error_code = NULL, next_attempt_at = NOW() + INTERVAL '5 minutes', updated_at = NOW() WHERE invoice_id = @id",
                conn);
            cmd.Parameters.AddWithValue("id", invRegId);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }

        var regStatusResp = await clientAuditorA.GetAsync($"/api/v1/invoices/{invRegId}/submission");
        Assert.Equal(HttpStatusCode.OK, regStatusResp.StatusCode);
        var regStatus = (await regStatusResp.Content.ReadFromJsonAsync<SubmissionStatusResponse>())!;
        Assert.Equal("Succeeded", regStatus.State);
        Assert.Equal(1, regStatus.AttemptCount);
        Assert.Null(regStatus.NextAttemptAt);
        Assert.Equal(regRef, regStatus.RegistrationReference);
        Assert.NotNull(regStatus.RegisteredAt);
        Assert.Null(regStatus.RejectionCode);

        // GET /registration-receipt returns JSON + honesty/security headers (Auditor allowed)
        var receiptResp = await clientAuditorA.GetAsync($"/api/v1/invoices/{invRegId}/registration-receipt");
        Assert.Equal(HttpStatusCode.OK, receiptResp.StatusCode);
        Assert.Equal("mock-v0", string.Join(",", receiptResp.Headers.GetValues("X-Mock-Ttn-Profile")));
        Assert.Equal("MOCK receipt, not a TTN countersignature", string.Join(",", receiptResp.Headers.GetValues("X-Mock-Ttn-Notice")));
        Assert.Equal("no-store", receiptResp.Headers.CacheControl?.ToString());
        Assert.Equal("nosniff", string.Join(",", receiptResp.Headers.GetValues("X-Content-Type-Options")));

        var receiptBody = (await receiptResp.Content.ReadFromJsonAsync<RegistrationReceiptResponse>())!;
        Assert.Equal(regRef, receiptBody.RegistrationReference);
        Assert.Equal(docSha, receiptBody.DocumentSha256);
        Assert.Equal("mock-k1", receiptBody.GatewayKeyId);
        Assert.Equal(compactReceipt, receiptBody.Receipt);

        // Additive DTO fields on GET /invoices/{id} and GET /invoices (and NEVER receipt)
        var detailJson = await clientAuditorA.GetStringAsync($"/api/v1/invoices/{invRegId}");
        using (var detailDoc = JsonDocument.Parse(detailJson))
        {
            var root = detailDoc.RootElement;
            Assert.Equal("Registered", root.GetProperty("status").GetString());
            Assert.Equal(regRef, root.GetProperty("registrationReference").GetString());
            Assert.True(root.TryGetProperty("submittedAt", out var subAt) && subAt.ValueKind == JsonValueKind.String);
            Assert.True(root.TryGetProperty("registeredAt", out var regAtProp) && regAtProp.ValueKind == JsonValueKind.String);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("rejectionCode").ValueKind);
            Assert.False(root.TryGetProperty("receipt", out _));
            Assert.False(root.TryGetProperty("ttnReceipt", out _));
        }

        var listJson = await clientAuditorA.GetStringAsync("/api/v1/invoices?status=Registered");
        using (var listDoc = JsonDocument.Parse(listJson))
        {
            var items = listDoc.RootElement.GetProperty("items");
            JsonElement? match = null;
            foreach (var item in items.EnumerateArray())
            {
                if (item.GetProperty("id").GetGuid() == invRegId)
                {
                    match = item;
                    break;
                }
            }
            Assert.True(match.HasValue);
            Assert.Equal(regRef, match.Value.GetProperty("registrationReference").GetString());
            Assert.False(match.Value.TryGetProperty("receipt", out _));
        }

        // 4. Simulate worker Rejected via IInvoiceSubmissionStateService.MarkRejectedAsync
        var (invRejId, _, _) = await CreateSignedInvoiceAsync(clientAdminA);
        Assert.Equal(HttpStatusCode.Accepted, (await clientAdminA.PostAsync($"/api/v1/invoices/{invRejId}/submit", null)).StatusCode);

        using (var scope = factory.Services.CreateScope())
        {
            var bgTenant = scope.ServiceProvider.GetRequiredService<BackgroundTenantContext>();
            bgTenant.SetTenant(tenantA);
            try
            {
                var uow = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
                var stateSvc = scope.ServiceProvider.GetRequiredService<IInvoiceSubmissionStateService>();
                await uow.BeginTransactionAsync();
                await stateSvc.MarkRejectedAsync(new RejectInvoiceSubmissionCommand(
                    invRejId, "mock_ttn.rejected_invalid_supplier", DateTimeOffset.UtcNow));
                await uow.CommitAsync();
            }
            finally
            {
                bgTenant.Clear();
            }
        }

        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "UPDATE submission.submissions SET state = 4, attempt_count = 1, last_error_code = 'mock_ttn.rejected_invalid_supplier', updated_at = NOW() WHERE invoice_id = @id",
                conn);
            cmd.Parameters.AddWithValue("id", invRejId);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }

        var rejStatus = (await (await clientAuditorA.GetAsync($"/api/v1/invoices/{invRejId}/submission"))
            .Content.ReadFromJsonAsync<SubmissionStatusResponse>())!;
        Assert.Equal("Rejected", rejStatus.State);
        Assert.Null(rejStatus.NextAttemptAt);
        Assert.Equal("mock_ttn.rejected_invalid_supplier", rejStatus.LastErrorCode);
        Assert.Equal("mock_ttn.rejected_invalid_supplier", rejStatus.RejectionCode);
        Assert.Null(rejStatus.RegistrationReference);
        Assert.Null(rejStatus.RegisteredAt);

        // Rejected invoice -> 409 invoice.not_registered on /registration-receipt
        await AssertProblemDetailsAsync(await clientAuditorA.GetAsync($"/api/v1/invoices/{invRejId}/registration-receipt"), HttpStatusCode.Conflict, "invoice.not_registered");

        // 5. Simulate DeadLettered submission
        var (invDeadId, _, _) = await CreateSignedInvoiceAsync(clientAdminA);
        Assert.Equal(HttpStatusCode.Accepted, (await clientAdminA.PostAsync($"/api/v1/invoices/{invDeadId}/submit", null)).StatusCode);

        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand(
                "UPDATE submission.submissions SET state = 5, attempt_count = 6, last_error_code = 'submission.max_attempts_exceeded', updated_at = NOW() WHERE invoice_id = @id",
                conn);
            cmd.Parameters.AddWithValue("id", invDeadId);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }

        var deadStatus = (await (await clientAuditorA.GetAsync($"/api/v1/invoices/{invDeadId}/submission"))
            .Content.ReadFromJsonAsync<SubmissionStatusResponse>())!;
        Assert.Equal("DeadLettered", deadStatus.State);
        Assert.Equal(6, deadStatus.AttemptCount);
        Assert.Null(deadStatus.NextAttemptAt);
        Assert.Equal("submission.max_attempts_exceeded", deadStatus.LastErrorCode);
        Assert.Null(deadStatus.RegistrationReference);
        Assert.Null(deadStatus.RegisteredAt);
        Assert.Null(deadStatus.RejectionCode);
    }

    [Fact]
    public async Task PostResubmit_EnforcesAdminRbacStatesMaxCapValidationTenantIsolationAndAuditChain()
    {
        var (tenantA, adminA, accountantA, auditorA, adminB, password) = await SeedTwoTenantUsersWithAccountantAsync();

        using var factory = _fixture.CreateApiFactory(builder =>
        {
            builder.UseSetting("Submission:Resubmit:MaxResubmits", "2");
        });

        var unauthClient = factory.CreateClient();
        var clientAdminA = factory.CreateClient();
        var clientAcctA = factory.CreateClient();
        var clientAudA = factory.CreateClient();
        var clientAdminB = factory.CreateClient();

        clientAdminA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientAdminA, adminA, password));
        clientAcctA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientAcctA, accountantA, password));
        clientAudA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientAudA, auditorA, password));
        clientAdminB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientAdminB, adminB, password));

        // 1. Unanon -> 401; non-Admin -> 403; invalid id -> 400; missing -> 404
        Assert.Equal(HttpStatusCode.Unauthorized, (await unauthClient.PostAsync($"/api/v1/invoices/{Guid.NewGuid()}/submission/resubmit", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await clientAcctA.PostAsync($"/api/v1/invoices/{Guid.NewGuid()}/submission/resubmit", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await clientAudA.PostAsync($"/api/v1/invoices/{Guid.NewGuid()}/submission/resubmit", null)).StatusCode);
        await AssertProblemDetailsAsync(await clientAdminA.PostAsync("/api/v1/invoices/not-a-guid/submission/resubmit", null), HttpStatusCode.BadRequest, "request.invalid_id");
        await AssertProblemDetailsAsync(await clientAdminA.PostAsync($"/api/v1/invoices/{Guid.NewGuid()}/submission/resubmit", null), HttpStatusCode.NotFound, "invoice.not_found");

        // 2. Draft, Issued, Signed (never submitted) -> 409 submission.not_resubmittable
        var draftCreate = await clientAdminA.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload());
        Assert.Equal(HttpStatusCode.Created, draftCreate.StatusCode);
        var draftOnly = (await draftCreate.Content.ReadFromJsonAsync<InvoiceDetailResponse>())!;
        await AssertProblemDetailsAsync(
            await clientAdminA.PostAsync($"/api/v1/invoices/{draftOnly.Id}/submission/resubmit", null),
            HttpStatusCode.Conflict,
            "submission.not_resubmittable");

        var (signedNotSubmittedId, _, _) = await CreateSignedInvoiceAsync(clientAdminA);
        await AssertProblemDetailsAsync(
            await clientAdminA.PostAsync($"/api/v1/invoices/{signedNotSubmittedId}/submission/resubmit", null),
            HttpStatusCode.Conflict,
            "submission.not_resubmittable");

        // Cross-tenant access by Tenant B Admin -> 404 invoice.not_found
        await AssertProblemDetailsAsync(
            await clientAdminB.PostAsync($"/api/v1/invoices/{signedNotSubmittedId}/submission/resubmit", null),
            HttpStatusCode.NotFound,
            "invoice.not_found");

        // 3. Pending & InFlight -> 409 submission.not_resubmittable
        var submitResp = await clientAdminA.PostAsync($"/api/v1/invoices/{signedNotSubmittedId}/submit", null);
        Assert.Equal(HttpStatusCode.Accepted, submitResp.StatusCode);
        await AssertProblemDetailsAsync(
            await clientAdminA.PostAsync($"/api/v1/invoices/{signedNotSubmittedId}/submission/resubmit", null),
            HttpStatusCode.Conflict,
            "submission.not_resubmittable");

        // Simulate InFlight (state=2) -> still 409 submission.not_resubmittable
        await SetSubmissionStateSqlAsync(signedNotSubmittedId, state: 2, attemptCount: 1, lastErrorCode: null);
        await AssertProblemDetailsAsync(
            await clientAdminA.PostAsync($"/api/v1/invoices/{signedNotSubmittedId}/submission/resubmit", null),
            HttpStatusCode.Conflict,
            "submission.not_resubmittable");

        // Simulate Succeeded (state=3) and Rejected (state=4) -> 409 submission.not_resubmittable
        await SetSubmissionStateSqlAsync(signedNotSubmittedId, state: 3, attemptCount: 1, lastErrorCode: null);
        await AssertProblemDetailsAsync(
            await clientAdminA.PostAsync($"/api/v1/invoices/{signedNotSubmittedId}/submission/resubmit", null),
            HttpStatusCode.Conflict,
            "submission.not_resubmittable");

        await SetSubmissionStateSqlAsync(signedNotSubmittedId, state: 4, attemptCount: 1, lastErrorCode: "mock_ttn.rejected_invalid_supplier");
        await AssertProblemDetailsAsync(
            await clientAdminA.PostAsync($"/api/v1/invoices/{signedNotSubmittedId}/submission/resubmit", null),
            HttpStatusCode.Conflict,
            "submission.not_resubmittable");

        // 4. Transition to DeadLettered (state=5): reject strict invalid body shapes first, then succeed
        await SetSubmissionStateSqlAsync(signedNotSubmittedId, state: 5, attemptCount: 6, lastErrorCode: "submission.max_attempts_exceeded");

        var unknownProp = await clientAdminA.PostAsync(
            $"/api/v1/invoices/{signedNotSubmittedId}/submission/resubmit",
            new StringContent("{\"extra\":1}", Encoding.UTF8, "application/json"));
        await AssertProblemDetailsAsync(unknownProp, HttpStatusCode.BadRequest, "request.unknown_property");

        var resubmit1 = await clientAdminA.PostAsync($"/api/v1/invoices/{signedNotSubmittedId}/submission/resubmit", null);
        Assert.Equal(HttpStatusCode.Accepted, resubmit1.StatusCode);
        Assert.Equal($"/api/v1/invoices/{signedNotSubmittedId}/submission", resubmit1.Headers.Location?.ToString());

        var body1 = (await resubmit1.Content.ReadFromJsonAsync<ResubmitSubmissionResponse>())!;
        Assert.Equal(signedNotSubmittedId, body1.InvoiceId);
        Assert.Equal("Submitted", body1.Status);
        Assert.Equal("Pending", body1.SubmissionState);
        Assert.Equal(1, body1.ResubmitCount);
        Assert.NotEqual(Guid.Empty, body1.ResubmittedByUserId);

        var statusAfter1 = (await (await clientAudA.GetAsync($"/api/v1/invoices/{signedNotSubmittedId}/submission"))
            .Content.ReadFromJsonAsync<SubmissionStatusResponse>())!;
        Assert.Equal("Pending", statusAfter1.State);
        Assert.Equal(0, statusAfter1.AttemptCount);
        Assert.Null(statusAfter1.LastErrorCode);
        Assert.Equal(1, statusAfter1.ResubmitCount);
        Assert.NotNull(statusAfter1.LastResubmittedAt);
        Assert.True((body1.ResubmittedAt - statusAfter1.LastResubmittedAt!.Value).Duration() < TimeSpan.FromMilliseconds(1));
        Assert.Equal(body1.ResubmittedByUserId, statusAfter1.LastResubmittedByUserId);

        // 5. Dead-letter again -> 2nd resubmit succeeds; dead-letter again -> 3rd hits MaxResubmits=2 -> 409 submission.max_resubmits_exceeded
        await SetSubmissionStateSqlAsync(signedNotSubmittedId, state: 5, attemptCount: 6, lastErrorCode: "submission.gateway_timeout");
        var resubmit2 = await clientAdminA.PostAsync($"/api/v1/invoices/{signedNotSubmittedId}/submission/resubmit", null);
        Assert.Equal(HttpStatusCode.Accepted, resubmit2.StatusCode);
        var body2 = (await resubmit2.Content.ReadFromJsonAsync<ResubmitSubmissionResponse>())!;
        Assert.Equal(2, body2.ResubmitCount);
        Assert.Equal(body1.SubmissionId, body2.SubmissionId);

        await SetSubmissionStateSqlAsync(signedNotSubmittedId, state: 5, attemptCount: 6, lastErrorCode: "submission.gateway_timeout");
        await AssertProblemDetailsAsync(
            await clientAdminA.PostAsync($"/api/v1/invoices/{signedNotSubmittedId}/submission/resubmit", null),
            HttpStatusCode.Conflict,
            "submission.max_resubmits_exceeded");

        // 6. Verify audit log & hash chain remain intact with non-sensitive details
        var auditResp = await clientAudA.GetFromJsonAsync<AuditLogPageDto>($"/api/v1/audit?entityId={signedNotSubmittedId}&pageSize=50");
        Assert.NotNull(auditResp);
        var resubmitAudits = auditResp!.Items.Where(i => i.Action == "InvoiceSubmissionResubmitted").ToList();
        Assert.Equal(2, resubmitAudits.Count);
        Assert.All(resubmitAudits, a =>
        {
            Assert.Contains($"SubmissionId={body1.SubmissionId}", a.Details ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain(adminA, a.Details ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(password, a.Details ?? string.Empty, StringComparison.Ordinal);
        });

        var verify = await clientAudA.GetFromJsonAsync<AuditChainVerifyResultDto>("/api/v1/audit/verify");
        Assert.NotNull(verify);
        Assert.Equal(tenantA.Value, verify!.TenantId);
        Assert.True(verify.IsValid, verify.FailureReason);
    }

    [Fact]
    public async Task PostResubmit_ConcurrentDoubleClick_AllowsOnlyOneTransition()
    {
        var (_, adminEmail, _, _, _, password) = await SeedTwoTenantUsersWithAccountantAsync();

        using var factory = _fixture.CreateApiFactory();
        var client1 = factory.CreateClient();
        var client2 = factory.CreateClient();
        var token = await LoginAsync(client1, adminEmail, password);
        client1.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        client2.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var (invoiceId, _, _) = await CreateSignedInvoiceAsync(client1);
        Assert.Equal(HttpStatusCode.Accepted, (await client1.PostAsync($"/api/v1/invoices/{invoiceId}/submit", null)).StatusCode);
        await SetSubmissionStateSqlAsync(invoiceId, state: 5, attemptCount: 6, lastErrorCode: "submission.max_attempts_exceeded");

        using var gate = new ManualResetEventSlim(false);
        var t1 = Task.Run(async () =>
        {
            gate.Wait();
            return await client1.PostAsync($"/api/v1/invoices/{invoiceId}/submission/resubmit", null);
        });
        var t2 = Task.Run(async () =>
        {
            gate.Wait();
            return await client2.PostAsync($"/api/v1/invoices/{invoiceId}/submission/resubmit", null);
        });

        gate.Set();
        var responses = await Task.WhenAll(t1, t2);
        var statuses = responses.Select(r => r.StatusCode).OrderBy(s => (int)s).ToArray();
        Assert.Equal([HttpStatusCode.Accepted, HttpStatusCode.Conflict], statuses);

        var conflictResp = responses.Single(r => r.StatusCode == HttpStatusCode.Conflict);
        await AssertProblemDetailsAsync(conflictResp, HttpStatusCode.Conflict, "submission.not_resubmittable");

        var statusAfter = (await (await client1.GetAsync($"/api/v1/invoices/{invoiceId}/submission"))
            .Content.ReadFromJsonAsync<SubmissionStatusResponse>())!;
        Assert.Equal(1, statusAfter.ResubmitCount);
        Assert.Equal("Pending", statusAfter.State);
    }

    private async Task SetSubmissionStateSqlAsync(Guid invoiceId, short state, int attemptCount, string? lastErrorCode)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(
            @"UPDATE submission.submissions
              SET state = @state,
                  attempt_count = @attemptCount,
                  next_attempt_at = NOW(),
                  claim_token = CASE WHEN @state = 2 THEN gen_random_uuid() ELSE NULL END,
                  lease_expires_at = CASE WHEN @state = 2 THEN NOW() + interval '2 minutes' ELSE NULL END,
                  last_error_code = @err,
                  updated_at = NOW()
              WHERE invoice_id = @id;",
            conn);
        cmd.Parameters.AddWithValue("state", state);
        cmd.Parameters.AddWithValue("attemptCount", attemptCount);
        cmd.Parameters.AddWithValue("err", (object?)lastErrorCode ?? DBNull.Value);
        cmd.Parameters.AddWithValue("id", invoiceId);
        Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
    }

    private async Task<(TenantId TenantA, string AdminA, string AccountantA, string AuditorA, string AdminB, string Password)> SeedTwoTenantUsersWithAccountantAsync()
    {
        var tenantA = TenantId.New();
        var tenantB = TenantId.New();
        var hasher = new PasswordHasher<User>();
        const string password = "StrongSubMultiP@ss#2026!";

        var adminA = $"resub-adm-a-{Guid.NewGuid():N}@a.tn";
        var accountantA = $"resub-acct-a-{Guid.NewGuid():N}@a.tn";
        var auditorA = $"resub-aud-a-{Guid.NewGuid():N}@a.tn";
        var adminB = $"resub-adm-b-{Guid.NewGuid():N}@b.tn";
        var now = DateTimeOffset.UtcNow;

        await using var db = _fixture.CreateIdentityContext();
        db.Users.AddRange(
            new User(Guid.NewGuid(), tenantA, adminA, hasher.HashPassword(null!, password), UserRole.Admin, now, true),
            new User(Guid.NewGuid(), tenantA, accountantA, hasher.HashPassword(null!, password), UserRole.Accountant, now, true),
            new User(Guid.NewGuid(), tenantA, auditorA, hasher.HashPassword(null!, password), UserRole.Auditor, now, true),
            new User(Guid.NewGuid(), tenantB, adminB, hasher.HashPassword(null!, password), UserRole.Admin, now, true));
        await db.SaveChangesAsync();

        await using var invDbA = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantA));
        invDbA.TenantProfiles.Add(new TenantProfile(tenantA, "Tenant A Resub SARL", "1234567/A/A/M/000", "Tunis A", now));
        await invDbA.SaveChangesAsync();

        await using var invDbB = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantB));
        invDbB.TenantProfiles.Add(new TenantProfile(tenantB, "Tenant B Resub SARL", "2234567/B/B/M/000", "Tunis B", now));
        await invDbB.SaveChangesAsync();

        return (tenantA, adminA, accountantA, auditorA, adminB, password);
    }

    private sealed record AuditLogPageDto(List<AuditLogEntryDto> Items, int Total);
    private sealed record AuditLogEntryDto(Guid Id, string Action, string EntityType, string EntityId, string? Details);
    private sealed record AuditChainVerifyResultDto(Guid TenantId, bool IsValid, string? FailureReason);

    private async Task<(TenantId TenantId, string Email, string Password)> SeedUserWithProfileAsync(UserRole role)
    {
        var tenantId = TenantId.New();
        var hasher = new PasswordHasher<User>();
        const string password = "StrongSubP@ss#2026!";
        var email = $"sub-{role.ToString().ToLowerInvariant()}-{Guid.NewGuid():N}@tenant.tn";

        await using var db = _fixture.CreateIdentityContext();
        db.Users.Add(new User(Guid.NewGuid(), tenantId, email, hasher.HashPassword(null!, password), role, DateTimeOffset.UtcNow, true));
        await db.SaveChangesAsync();

        await using var invDb = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId));
        invDb.TenantProfiles.Add(new TenantProfile(tenantId, "Tenant Sub SARL", "1234567/A/A/M/000", "10 Avenue Habib Bourguiba, Tunis", DateTimeOffset.UtcNow));
        await invDb.SaveChangesAsync();

        return (tenantId, email, password);
    }

    private async Task<(TenantId TenantA, string AdminA, string AuditorA, string AdminB, string Password)> SeedTwoTenantUsersAsync()
    {
        var tenantA = TenantId.New();
        var tenantB = TenantId.New();
        var hasher = new PasswordHasher<User>();
        const string password = "StrongSubMultiP@ss#2026!";

        var adminA = $"sub-adm-a-{Guid.NewGuid():N}@a.tn";
        var auditorA = $"sub-aud-a-{Guid.NewGuid():N}@a.tn";
        var adminB = $"sub-adm-b-{Guid.NewGuid():N}@b.tn";
        var now = DateTimeOffset.UtcNow;

        await using var db = _fixture.CreateIdentityContext();
        db.Users.AddRange(
            new User(Guid.NewGuid(), tenantA, adminA, hasher.HashPassword(null!, password), UserRole.Admin, now, true),
            new User(Guid.NewGuid(), tenantA, auditorA, hasher.HashPassword(null!, password), UserRole.Auditor, now, true),
            new User(Guid.NewGuid(), tenantB, adminB, hasher.HashPassword(null!, password), UserRole.Admin, now, true));
        await db.SaveChangesAsync();

        await using var invDbA = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantA));
        invDbA.TenantProfiles.Add(new TenantProfile(tenantA, "Tenant A Sub SARL", "1234567/A/A/M/000", "Tunis A", now));
        await invDbA.SaveChangesAsync();

        await using var invDbB = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantB));
        invDbB.TenantProfiles.Add(new TenantProfile(tenantB, "Tenant B Sub SARL", "2234567/B/B/M/000", "Tunis B", now));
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

    private static async Task<(Guid Id, string Number, byte[] SignedXmlBytes)> CreateSignedInvoiceAsync(HttpClient client)
    {
        var createResp = await client.PostAsJsonAsync("/api/v1/invoices", ValidDraftPayload());
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);
        var draft = (await createResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>())!;

        var issueResp = await client.PostAsync($"/api/v1/invoices/{draft.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, issueResp.StatusCode);
        var issued = (await issueResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>())!;

        var signResp = await client.PostAsync($"/api/v1/invoices/{draft.Id}/sign", null);
        Assert.Equal(HttpStatusCode.OK, signResp.StatusCode);

        var xmlResp = await client.GetAsync($"/api/v1/invoices/{draft.Id}/signed-document");
        Assert.Equal(HttpStatusCode.OK, xmlResp.StatusCode);
        var bytes = await xmlResp.Content.ReadAsByteArrayAsync();

        return (draft.Id, issued.Number!, bytes);
    }

    private static object ValidDraftPayload() => new
    {
        issueDate = "2026-05-10",
        customer = new
        {
            name = "Acme Submission Client SARL",
            address = "10 Rue de Carthage, Tunis",
            matriculeFiscal = "7654321/B/B/M/000"
        },
        lines = new[]
        {
            new
            {
                description = "Platform Subscription",
                quantity = 2m,
                unitPriceExclTax = 150m,
                vatRate = 0.19m
            }
        }
    };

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

    private sealed class InMemoryLogSink : ILogEventSink
    {
        public ConcurrentBag<LogEvent> Events { get; } = new();
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private sealed class PostSubmitEtagInterceptorState
    {
        public bool ThrowOnGetById { get; set; }
        public bool ReturnNullOnGetById { get; set; }
        public string ExceptionMessage { get; } = "SENSITIVE_SUBMIT_ETAG_MARKER_DO_NOT_LOG_9911";
    }

    private sealed class PostSubmitEtagInterceptingInvoiceService(
        IInvoiceApplicationService inner,
        PostSubmitEtagInterceptorState state) : IInvoiceApplicationService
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
}
