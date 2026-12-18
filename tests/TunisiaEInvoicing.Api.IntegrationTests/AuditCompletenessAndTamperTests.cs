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
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;
using TunisiaEInvoicing.Api.Contracts.Invoices;
using TunisiaEInvoicing.Api.Endpoints;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Audit.Persistence;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Domain;
using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Submission;
using TunisiaEInvoicing.Modules.Submission.Contracts;
using Xunit;

[Collection(ApiPostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class AuditCompletenessAndTamperTests
{
    private readonly ApiPostgresFixture _fixture;

    public AuditCompletenessAndTamperTests(ApiPostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private static readonly Dictionary<InvoiceStatus, string[]> ExpectedAuditActionsByInvoiceStatus = new()
    {
        [InvoiceStatus.Draft] = ["DraftCreated", "DraftUpdated", "CreditNoteDraftCreated"],
        [InvoiceStatus.Issued] = ["Issued"],
        [InvoiceStatus.Signed] = ["InvoiceSigned"],
        [InvoiceStatus.Submitted] = ["InvoiceSubmissionQueued"],
        [InvoiceStatus.Registered] = ["InvoiceRegistered"],
        [InvoiceStatus.Rejected] = ["InvoiceRejected"]
    };

    private static readonly Dictionary<(string Method, string Route), string[]> ExpectedAuditActionsByMutatingEndpoint = new()
    {
        [("POST", "/api/v1/auth/login")] = ["UserLoginSuccess", "UserLoginFailed", "UserAccountLocked"],
        [("PUT", "/api/v1/tenant/profile")] = ["TenantProfileCreated", "TenantProfileUpdated"],
        [("POST", "/api/v1/invoices")] = ["DraftCreated"],
        [("PUT", "/api/v1/invoices/{id}")] = ["DraftUpdated"],
        [("POST", "/api/v1/invoices/{id}/issue")] = ["Issued"],
        [("POST", "/api/v1/invoices/{id}/credit-notes")] = ["CreditNoteDraftCreated"],
        [("POST", "/api/v1/invoices/{id}/sign")] = ["InvoiceSigned", "InvoiceSigningFailed"],
        [("POST", "/api/v1/invoices/{id}/submit")] = ["InvoiceSubmissionQueued"],
        [("POST", "/api/v1/invoices/{id}/submission/resubmit")] = ["InvoiceSubmissionResubmitted"],
        [("POST", "/api/v1/verification/users/{userId:guid}/deactivate")] = ["UserDeactivated"]
    };

    // Development/Testing verification routes that do not persist database state.
    private static readonly HashSet<(string Method, string Route)> StatelessNonPersistingMutatingProbes =
    [
        ("POST", "/api/v1/verification/permissions/invoice-create"),
        ("POST", "/api/v1/verification/permissions/invoice-issue"),
        ("POST", "/api/v1/verification/tenant-echo")
    ];

    [Fact]
    public void StructuralAuditCoverageGate_EveryInvoiceStatusAndMutatingRouteIsExplicitlyAccountedFor()
    {
        // 1. Every InvoiceStatus enum value must have declared expected audit actions.
        var allStatuses = Enum.GetValues<InvoiceStatus>();
        foreach (var status in allStatuses)
        {
            Assert.True(
                ExpectedAuditActionsByInvoiceStatus.TryGetValue(status, out var actions) && actions.Length > 0,
                $"InvoiceStatus '{status}' has no declared expected audit action(s) in {nameof(ExpectedAuditActionsByInvoiceStatus)}.");
        }

        // 2. Every mutating HTTP endpoint (POST/PUT/PATCH/DELETE) mapped by the host must either declare expected audit action(s)
        //    or be explicitly listed as a stateless non-persisting probe.
        using var factory = _fixture.CreateApiFactory(b => b.UseEnvironment("Development"));
        var endpointDataSource = factory.Services.GetRequiredService<EndpointDataSource>();

        var mutatingMethods = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "POST", "PUT", "PATCH", "DELETE" };
        var discoveredMutatingEndpoints = new List<(string Method, string Route)>();

        foreach (var endpoint in endpointDataSource.Endpoints.OfType<RouteEndpoint>())
        {
            var route = "/" + (endpoint.RoutePattern.RawText ?? string.Empty).Trim('/');
            var methods = endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods ?? [];
            foreach (var method in methods)
            {
                if (mutatingMethods.Contains(method))
                {
                    discoveredMutatingEndpoints.Add((method.ToUpperInvariant(), route));
                }
            }
        }

        Assert.NotEmpty(discoveredMutatingEndpoints);

        foreach (var routeKey in discoveredMutatingEndpoints)
        {
            var isAudited = ExpectedAuditActionsByMutatingEndpoint.ContainsKey(routeKey);
            var isStatelessProbe = StatelessNonPersistingMutatingProbes.Contains(routeKey);

            Assert.True(
                isAudited || isStatelessProbe,
                $"Unclassified mutating endpoint '{routeKey.Method} {routeKey.Route}'. Register expected audit actions in {nameof(ExpectedAuditActionsByMutatingEndpoint)} and verify it in {nameof(EveryMutatingOperationAndLifecycleTransition_EmitsExpectedAuditActionAndValidPerTenantHashChain)}.");
        }
    }

    [Fact]
    public async Task EveryMutatingOperationAndLifecycleTransition_EmitsExpectedAuditActionAndValidPerTenantHashChain()
    {
        var (tenantId, adminEmail, acctEmail, auditorEmail, adminId, acctId, password) = await SeedTenantUsersAsync();

        var behaviorsByInvoiceNumber = new ConcurrentDictionary<string, Queue<GatewaySubmitOutcome>>(StringComparer.Ordinal);
        using var factory = _fixture.CreateApiFactory(builder =>
        {
            builder.UseEnvironment("Development");
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IMockTtnGatewayClient>();
                services.AddScoped<IMockTtnGatewayClient>(_ => new ScriptedMockTtnGatewayClient(behaviorsByInvoiceNumber));
                services.RemoveAll<IMockTtnReceiptVerifier>();
                services.AddScoped<IMockTtnReceiptVerifier>(_ => new DeterministicTestReceiptVerifier());
            });
        });

        var clientAdmin = factory.CreateClient();
        var clientAcct = factory.CreateClient();
        var clientAuditor = factory.CreateClient();

        // 1. Identity failed logins (5x -> lockout) + successful logins -> UserLoginFailed, UserAccountLocked, UserLoginSuccess
        for (var attempt = 1; attempt <= 5; attempt++)
        {
            var badLogin = await clientAcct.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(acctEmail, "WrongPass#123"));
            Assert.Equal(HttpStatusCode.Unauthorized, badLogin.StatusCode);
        }

        var adminToken = await LoginAsync(clientAdmin, adminEmail, password);
        clientAdmin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);

        // 2. Identity user deactivation -> UserDeactivated (and repeat call is idempotent without duplicate entry)
        var deact1 = await clientAdmin.PostAsync($"/api/v1/verification/users/{acctId}/deactivate", null);
        Assert.Equal(HttpStatusCode.OK, deact1.StatusCode);
        var deact2 = await clientAdmin.PostAsync($"/api/v1/verification/users/{acctId}/deactivate", null);
        Assert.Equal(HttpStatusCode.OK, deact2.StatusCode);

        // 3. TenantProfile create & update -> TenantProfileCreated, TenantProfileUpdated
        var profileCreate = await clientAdmin.PutAsJsonAsync("/api/v1/tenant/profile", new
        {
            legalName = "Coverage Supplier SARL",
            matriculeFiscal = "1234567/A/A/M/000",
            address = "1 Rue Auditee, Tunis"
        });
        Assert.Equal(HttpStatusCode.Created, profileCreate.StatusCode);
        var createdProfileEtag = profileCreate.Headers.ETag!.ToString();

        using (var updateReq = new HttpRequestMessage(HttpMethod.Put, "/api/v1/tenant/profile")
        {
            Content = JsonContent.Create(new
            {
                legalName = "Coverage Supplier v2 SARL",
                matriculeFiscal = "1234567/A/A/M/000",
                address = "2 Rue Auditee, Tunis"
            })
        })
        {
            updateReq.Headers.TryAddWithoutValidation("If-Match", createdProfileEtag);
            var profileUpdate = await clientAdmin.SendAsync(updateReq);
            Assert.Equal(HttpStatusCode.OK, profileUpdate.StatusCode);
        }

        // 4. Draft create, draft replace, issue, credit-note create, sign -> DraftCreated, DraftUpdated, Issued, CreditNoteDraftCreated, InvoiceSigned
        var draftCreate = await clientAdmin.PostAsJsonAsync("/api/v1/invoices", SampleDraftBody("Client Register SARL"));
        Assert.Equal(HttpStatusCode.Created, draftCreate.StatusCode);
        var draftEtag = draftCreate.Headers.ETag!.ToString();
        var draft = (await draftCreate.Content.ReadFromJsonAsync<InvoiceDetailResponse>())!;

        using (var replaceReq = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/invoices/{draft.Id}")
        {
            Content = JsonContent.Create(SampleDraftBody("Client Register Updated SARL"))
        })
        {
            replaceReq.Headers.TryAddWithoutValidation("If-Match", draftEtag);
            var replaceResp = await clientAdmin.SendAsync(replaceReq);
            Assert.Equal(HttpStatusCode.OK, replaceResp.StatusCode);
        }

        var issue1 = await clientAdmin.PostAsync($"/api/v1/invoices/{draft.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, issue1.StatusCode);
        var issued1 = (await issue1.Content.ReadFromJsonAsync<InvoiceDetailResponse>())!;

        var cnCreate = await clientAdmin.PostAsJsonAsync($"/api/v1/invoices/{draft.Id}/credit-notes", new
        {
            issueDate = "2026-05-11",
            lines = new[] { new { description = "Avoir partiel", quantity = 1m, unitPriceExclTax = 20m, vatRate = 0.19m } }
        });
        Assert.Equal(HttpStatusCode.Created, cnCreate.StatusCode);

        var sign1 = await clientAdmin.PostAsync($"/api/v1/invoices/{draft.Id}/sign", null);
        Assert.Equal(HttpStatusCode.OK, sign1.StatusCode);

        // Create two more signed invoices for Rejected and DeadLettered worker paths
        var (inv2Id, inv2Number) = await CreateIssuedAndSignedInvoiceAsync(clientAdmin, "Client Reject SARL");
        var (inv3Id, inv3Number) = await CreateIssuedAndSignedInvoiceAsync(clientAdmin, "Client DeadLetter SARL");

        // 5. Enqueue all 3 invoices -> InvoiceSubmissionQueued
        Assert.Equal(HttpStatusCode.Accepted, (await clientAdmin.PostAsync($"/api/v1/invoices/{draft.Id}/submit", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await clientAdmin.PostAsync($"/api/v1/invoices/{inv2Id}/submit", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Accepted, (await clientAdmin.PostAsync($"/api/v1/invoices/{inv3Id}/submit", null)).StatusCode);

        // Script outcomes:
        // inv1: transient 503 first -> SubmissionAttemptFailed, then Accepted200 -> InvoiceRegistered
        behaviorsByInvoiceNumber[issued1.Number!] = new Queue<GatewaySubmitOutcome>(
        [
            new(GatewayOutcomeKind.Transient, "submission.gateway_http_503", null, null, null, null, null),
            new(GatewayOutcomeKind.Accepted200, null, null, "MOCK-AABBCCDDEEFF0011", null, null, "hdr.payload.sig")
        ]);
        // inv2: Rejected422 -> InvoiceRejected
        behaviorsByInvoiceNumber[inv2Number] = new Queue<GatewaySubmitOutcome>(
        [
            new(GatewayOutcomeKind.Rejected422, "mock_ttn.rejected_invalid_supplier", null, null, null, null, null)
        ]);
        // inv3: DeadLetter -> SubmissionDeadLettered
        behaviorsByInvoiceNumber[inv3Number] = new Queue<GatewaySubmitOutcome>(
        [
            new(GatewayOutcomeKind.DeadLetter, "submission.gateway_auth_failed", null, null, null, null, null)
        ]);

        await DeferOtherTenantsPendingRowsAsync(tenantId.Value);
        var worker = factory.Services.GetServices<IHostedService>().OfType<SubmissionWorker>().Single();
        await worker.ProcessSingleBatchAsync(CancellationToken.None);

        // Allow inv1 retry due now, then process second batch for Accepted200
        await MakePendingRowDueNowAsync(draft.Id);
        await worker.ProcessSingleBatchAsync(CancellationToken.None);

        // Resubmit dead-lettered inv3 as Admin -> InvoiceSubmissionResubmitted (requeues inv3 -> Pending)
        var resubmit3 = await clientAdmin.PostAsync($"/api/v1/invoices/{inv3Id}/submission/resubmit", null);
        Assert.Equal(HttpStatusCode.Accepted, resubmit3.StatusCode);

        // 6. Query GET /api/v1/audit and GET /api/v1/audit/verify as Auditor
        var auditorToken = await LoginAsync(clientAuditor, auditorEmail, password);
        clientAuditor.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auditorToken);

        var auditPage = await clientAuditor.GetFromJsonAsync<PagedResponse<AuditLogItemResponse>>("/api/v1/audit?pageSize=100");
        Assert.NotNull(auditPage);
        var observedActions = auditPage!.Items.Select(a => a.Action).ToHashSet(StringComparer.Ordinal);

        // Assert every expected status & route action ran and was audited
        var requiredActions = ExpectedAuditActionsByInvoiceStatus.Values
            .SelectMany(a => a)
            .Concat(
            [
                "UserLoginFailed",
                "UserAccountLocked",
                "UserLoginSuccess",
                "UserDeactivated",
                "TenantProfileCreated",
                "TenantProfileUpdated",
                "SubmissionAttemptFailed",
                "SubmissionDeadLettered",
                "InvoiceSubmissionResubmitted"
            ])
            .Distinct(StringComparer.Ordinal);

        foreach (var required in requiredActions)
        {
            Assert.True(
                observedActions.Contains(required),
                $"Expected audit action '{required}' to be persisted after exercising all operations, but observed: [{string.Join(", ", observedActions)}].");
        }

        // Assert only 1 UserDeactivated was emitted despite 2 calls
        Assert.Equal(1, auditPage.Items.Count(a => a.Action == "UserDeactivated"));

        // Assert no PII, passwords, or JWTs leaked in Details
        foreach (var item in auditPage.Items)
        {
            var det = item.Details ?? string.Empty;
            Assert.DoesNotContain(adminEmail, det, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(acctEmail, det, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(password, det, StringComparison.Ordinal);
            Assert.DoesNotContain(adminToken, det, StringComparison.Ordinal);
            Assert.DoesNotContain("Client Register", det, StringComparison.OrdinalIgnoreCase);
        }

        // 7. Verify per-tenant SHA-256 hash chain via HTTP GET /api/v1/audit/verify
        var verifyResp = await clientAuditor.GetAsync("/api/v1/audit/verify");
        Assert.Equal(HttpStatusCode.OK, verifyResp.StatusCode);
        Assert.Equal("no-store", verifyResp.Headers.CacheControl?.ToString());

        var verified = await verifyResp.Content.ReadFromJsonAsync<AuditChainVerificationResponse>();
        Assert.NotNull(verified);
        Assert.Equal(tenantId.Value, verified!.TenantId);
        Assert.True(verified.IsValid, verified.FailureReason);
        Assert.Equal(auditPage.Total, verified.EntryCount);
        Assert.Equal(1, verified.FirstSequenceNumber);
        Assert.Equal(verified.EntryCount, verified.LastSequenceNumber);
        Assert.NotNull(verified.HeadHash);
        Assert.Null(verified.BrokenSequenceNumber);
        Assert.Null(verified.FailureReason);
    }

    [Fact]
    public async Task VerifyAuditChain_EnforcesRbacCrossTenantIsolationAndDetectsSqlTampering()
    {
        var (tenantA, adminA, acctA, auditorA, _, _, password) = await SeedTenantUsersAsync();
        var (tenantB, adminB, _, _, _, _, _) = await SeedTenantUsersAsync();

        using var factory = _fixture.CreateApiFactory();
        var clientUnauth = factory.CreateClient();
        var clientAdminA = factory.CreateClient();
        var clientAcctA = factory.CreateClient();
        var clientAudA = factory.CreateClient();
        var clientAdminB = factory.CreateClient();

        clientAdminA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientAdminA, adminA, password));
        clientAcctA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientAcctA, acctA, password));
        clientAudA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientAudA, auditorA, password));
        clientAdminB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientAdminB, adminB, password));

        // 1. RBAC: unauth -> 401, Accountant -> 403, Admin/Auditor -> 200
        Assert.Equal(HttpStatusCode.Unauthorized, (await clientUnauth.GetAsync("/api/v1/audit/verify")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await clientAcctA.GetAsync("/api/v1/audit/verify")).StatusCode);

        // Create events in both tenants so each has >= 2 chained entries
        await clientAdminA.PutAsJsonAsync("/api/v1/tenant/profile", new
        {
            legalName = "Tenant A Legal",
            matriculeFiscal = "1234567/A/A/M/000",
            address = "Tunis A"
        });
        await clientAdminB.PutAsJsonAsync("/api/v1/tenant/profile", new
        {
            legalName = "Tenant B Legal",
            matriculeFiscal = "7654321/B/B/M/000",
            address = "Tunis B"
        });

        var verifyA1 = await (await clientAdminA.GetAsync("/api/v1/audit/verify")).Content.ReadFromJsonAsync<AuditChainVerificationResponse>();
        var verifyAudA = await (await clientAudA.GetAsync("/api/v1/audit/verify")).Content.ReadFromJsonAsync<AuditChainVerificationResponse>();
        Assert.True(verifyA1!.IsValid);
        Assert.Equal(tenantA.Value, verifyA1.TenantId);
        Assert.Equal(verifyA1.HeadHash, verifyAudA!.HeadHash);

        // 2. Simulate compromised DB owner disabling append-only trigger and mutating seq=2 of Tenant B
        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
ALTER TABLE audit.audit_logs DISABLE TRIGGER trg_audit_logs_append_only;
UPDATE audit.audit_logs SET details = 'tampered-by-db-owner' WHERE tenant_id = @tenantB AND sequence_number = 2;
ALTER TABLE audit.audit_logs ENABLE TRIGGER trg_audit_logs_append_only;";
            cmd.Parameters.AddWithValue("@tenantB", tenantB.Value);
            await cmd.ExecuteNonQueryAsync();
        }

        // Tenant A remains 100% intact and valid; Tenant B detects entry_hash_mismatch at sequence 2
        var verifyAAfterTamper = await (await clientAdminA.GetAsync("/api/v1/audit/verify")).Content.ReadFromJsonAsync<AuditChainVerificationResponse>();
        Assert.True(verifyAAfterTamper!.IsValid);

        var verifyBAfterTamper = await (await clientAdminB.GetAsync("/api/v1/audit/verify")).Content.ReadFromJsonAsync<AuditChainVerificationResponse>();
        Assert.False(verifyBAfterTamper!.IsValid);
        Assert.Equal(2, verifyBAfterTamper.BrokenSequenceNumber);
        Assert.Equal("entry_hash_mismatch", verifyBAfterTamper.FailureReason);
    }

    [Fact]
    public async Task AuditHashChain_ConcurrentWritesForSameTenant_ProduceGaplessSequentialChain()
    {
        var (tenantId, adminEmail, _, _, _, _, password) = await SeedTenantUsersAsync();

        using var factory = _fixture.CreateApiFactory();
        var setupClient = factory.CreateClient();
        var token = await LoginAsync(setupClient, adminEmail, password);
        setupClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        Assert.Equal(HttpStatusCode.Created, (await setupClient.PutAsJsonAsync("/api/v1/tenant/profile", new
        {
            legalName = "Concurrent Audit SARL",
            matriculeFiscal = "1234567/A/A/M/000",
            address = "Tunis"
        })).StatusCode);

        const int parallelDrafts = 12;
        var responses = await Task.WhenAll(Enumerable.Range(1, parallelDrafts).Select(async idx =>
        {
            var c = factory.CreateClient();
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            return await c.PostAsJsonAsync("/api/v1/invoices", SampleDraftBody($"Client {idx}"));
        }));

        foreach (var resp in responses)
        {
            Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
        }

        var verifyResp = await setupClient.GetFromJsonAsync<AuditChainVerificationResponse>("/api/v1/audit/verify");
        Assert.NotNull(verifyResp);
        Assert.True(verifyResp!.IsValid, verifyResp.FailureReason);
        Assert.Equal(parallelDrafts + 2, verifyResp.EntryCount); // 1 UserLoginSuccess + 1 TenantProfileCreated + 12 DraftCreated
        Assert.Equal(1, verifyResp.FirstSequenceNumber);
        Assert.Equal(parallelDrafts + 2, verifyResp.LastSequenceNumber);

        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT sequence_number FROM audit.audit_logs WHERE tenant_id = @t ORDER BY sequence_number ASC;";
        cmd.Parameters.AddWithValue("@t", tenantId.Value);

        var seqs = new List<long>();
        await using var reader = await cmd.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            seqs.Add(reader.GetInt64(0));
        }

        Assert.Equal(Enumerable.Range(1, parallelDrafts + 2).Select(x => (long)x), seqs);
    }

    [Fact]
    public async Task VerifyAuditChain_RepeatedVerificationUnderConcurrentAuditWrites_AlwaysReturnsValid()
    {
        var (tenantId, adminEmail, _, _, _, _, password) = await SeedTenantUsersAsync();

        using var factory = _fixture.CreateApiFactory(builder =>
        {
            // This concurrency stress test invokes /api/v1/audit/verify 120 times in a tight loop to race DB writes.
            builder.UseSetting("RateLimiting:Expensive:PermitLimit", "500");
            builder.UseSetting("RateLimiting:Global:PermitLimit", "500");
        });
        var adminClient = factory.CreateClient();
        var token = await LoginAsync(adminClient, adminEmail, password);
        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        Assert.Equal(HttpStatusCode.Created, (await adminClient.PutAsJsonAsync("/api/v1/tenant/profile", new
        {
            legalName = "Concurrent Verify SARL",
            matriculeFiscal = "1234567/A/A/M/000",
            address = "Tunis"
        })).StatusCode);

        // Pre-seed initial entries so verification streams across hundreds of rows during concurrent writes.
        const int preSeedCount = 300;
        await using (var seedConn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await seedConn.OpenAsync();
            for (var i = 0; i < preSeedCount; i++)
            {
                await InsertDirectAuditRowAsync(seedConn, tenantId.Value, $"seed-{i}");
            }
        }

        var keepWriting = 1;
        const int verificationCalls = 120;
        const int maxConcurrentWrites = 2000;
        using var safetyCts = new CancellationTokenSource(TimeSpan.FromSeconds(45));

        var writerTask = Task.Run(async () =>
        {
            await using var writerConn = new NpgsqlConnection(_fixture.ConnectionString);
            await writerConn.OpenAsync(safetyCts.Token);

            var written = 0;
            while (Volatile.Read(ref keepWriting) == 1 && written < maxConcurrentWrites && !safetyCts.IsCancellationRequested)
            {
                await InsertDirectAuditRowAsync(writerConn, tenantId.Value, $"concurrent-{written}", safetyCts.Token);
                written++;
            }

            return written;
        }, safetyCts.Token);

        var verifyClient = factory.CreateClient();
        verifyClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var observedCounts = new List<long>(verificationCalls);
        try
        {
            for (var i = 0; i < verificationCalls; i++)
            {
                var response = await verifyClient.GetAsync("/api/v1/audit/verify", safetyCts.Token);
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);

                var body = await response.Content.ReadFromJsonAsync<AuditChainVerificationResponse>(cancellationToken: safetyCts.Token);
                Assert.NotNull(body);
                Assert.True(
                    body!.IsValid,
                    $"Concurrent /api/v1/audit/verify returned invalid at iteration {i}: reason='{body.FailureReason}', count={body.EntryCount}, brokenSeq={body.BrokenSequenceNumber}, lastSeq={body.LastSequenceNumber}.");
                Assert.Null(body.FailureReason);
                Assert.Equal(body.EntryCount, body.LastSequenceNumber);

                if (observedCounts.Count > 0)
                {
                    Assert.True(body.EntryCount >= observedCounts[^1]);
                }

                observedCounts.Add(body.EntryCount);
            }
        }
        finally
        {
            Volatile.Write(ref keepWriting, 0);
        }

        var writtenDuringVerify = await writerTask;
        Assert.True(writtenDuringVerify > 0, "Expected concurrent audit writer to commit entries during verification loop.");

        var finalVerify = await verifyClient.GetFromJsonAsync<AuditChainVerificationResponse>("/api/v1/audit/verify", safetyCts.Token);
        Assert.NotNull(finalVerify);
        Assert.True(finalVerify!.IsValid, finalVerify.FailureReason);
        Assert.Equal(preSeedCount + writtenDuringVerify + 2, finalVerify.EntryCount);
    }

    [Fact]
    public async Task VerifyAuditChain_AuditChainHeadsQueryFilterIsolatesTenants_EvenWhenHeadIsEmptyOrCorrupted()
    {
        var (tenantA, adminA, _, _, _, _, password) = await SeedTenantUsersAsync();
        var (tenantB, adminB, _, _, _, _, _) = await SeedTenantUsersAsync();

        using var factory = _fixture.CreateApiFactory();
        var clientA = factory.CreateClient();
        var clientB = factory.CreateClient();

        // Populate Tenant B logs + audit_chain_heads row first while Tenant A still has zero logs and no head row.
        clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientB, adminB, password));
        Assert.Equal(HttpStatusCode.Created, (await clientB.PutAsJsonAsync("/api/v1/tenant/profile", new
        {
            legalName = "Tenant B Head SARL",
            matriculeFiscal = "7654321/B/B/M/000",
            address = "Sfax"
        })).StatusCode);

        var auditOptions = new DbContextOptionsBuilder<AuditDbContext>()
            .UseNpgsql(_fixture.ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "audit"))
            .Options;

        await using (var auditDbAEmpty = new AuditDbContext(auditOptions, tenantContext: new StaticAuditTenantContext(tenantA)))
        {
            // Global query filter on AuditChainHeads must hide Tenant B's head from Tenant A.
            var visibleHeads = await auditDbAEmpty.AuditChainHeads.AsNoTracking().ToListAsync();
            Assert.Empty(visibleHeads);

            var emptyVerify = await new AuditChainVerificationService(auditDbAEmpty, new StaticAuditTenantContext(tenantA))
                .VerifyCurrentTenantAsync();
            Assert.True(emptyVerify.IsValid, emptyVerify.FailureReason);
            Assert.Equal(0, emptyVerify.EntryCount);
            Assert.Null(emptyVerify.HeadHash);
        }

        // Now create entries and a chain head for Tenant A.
        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientA, adminA, password));
        Assert.Equal(HttpStatusCode.Created, (await clientA.PutAsJsonAsync("/api/v1/tenant/profile", new
        {
            legalName = "Tenant A Head SARL",
            matriculeFiscal = "1234567/A/A/M/000",
            address = "Tunis"
        })).StatusCode);

        var tenantAInitial = await clientA.GetFromJsonAsync<AuditChainVerificationResponse>("/api/v1/audit/verify");
        Assert.NotNull(tenantAInitial);
        Assert.True(tenantAInitial!.IsValid);
        Assert.Equal(2, tenantAInitial.EntryCount);

        await using (var auditDbA = new AuditDbContext(auditOptions, tenantContext: new StaticAuditTenantContext(tenantA)))
        {
            var visibleHeads = await auditDbA.AuditChainHeads.AsNoTracking().ToListAsync();
            var singleHead = Assert.Single(visibleHeads);
            Assert.Equal(tenantA.Value, singleHead.TenantId);
        }

        // Corrupt Tenant B's audit_chain_heads row directly in SQL.
        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
UPDATE audit.audit_chain_heads
SET last_sequence_number = 999,
    last_entry_hash = repeat('f', 64)
WHERE tenant_id = @tenantB;";
            cmd.Parameters.AddWithValue("@tenantB", tenantB.Value);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }

        var tenantAAfter = await clientA.GetFromJsonAsync<AuditChainVerificationResponse>("/api/v1/audit/verify");
        Assert.NotNull(tenantAAfter);
        Assert.True(tenantAAfter!.IsValid, tenantAAfter.FailureReason);
        Assert.Equal(tenantAInitial.EntryCount, tenantAAfter.EntryCount);
        Assert.Equal(tenantAInitial.HeadHash, tenantAAfter.HeadHash);

        var tenantBAfter = await clientB.GetFromJsonAsync<AuditChainVerificationResponse>("/api/v1/audit/verify");
        Assert.NotNull(tenantBAfter);
        Assert.False(tenantBAfter!.IsValid);
        Assert.Equal("chain_head_mismatch", tenantBAfter.FailureReason);
    }

    private static async Task InsertDirectAuditRowAsync(
        NpgsqlConnection conn,
        Guid tenantId,
        string entityId,
        CancellationToken cancellationToken = default)
    {
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
INSERT INTO audit.audit_logs (id, tenant_id, entity_type, entity_id, action, details, created_at)
VALUES (@id, @tenantId, 'Invoice', @entityId, 'DraftUpdated', 'concurrent-verify-probe', @createdAt);";
        cmd.Parameters.AddWithValue("@id", Guid.NewGuid());
        cmd.Parameters.AddWithValue("@tenantId", tenantId);
        cmd.Parameters.AddWithValue("@entityId", entityId);
        cmd.Parameters.AddWithValue("@createdAt", DateTimeOffset.UtcNow);
        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }

    private sealed class StaticAuditTenantContext(TenantId tenantId) : ITenantContext
    {
        public TenantId CurrentTenantId { get; } = tenantId;
    }

    private async Task<(TenantId TenantId, string AdminEmail, string AcctEmail, string AuditorEmail, Guid AdminId, Guid AcctId, string Password)> SeedTenantUsersAsync()
    {
        var tenantId = TenantId.New();
        var hasher = new PasswordHasher<User>();
        const string password = "StrongAuditP@ss#2026!";

        var adminId = Guid.NewGuid();
        var acctId = Guid.NewGuid();
        var auditorId = Guid.NewGuid();

        var adminEmail = $"audit-adm-{Guid.NewGuid():N}@tenant.tn";
        var acctEmail = $"audit-act-{Guid.NewGuid():N}@tenant.tn";
        var auditorEmail = $"audit-aud-{Guid.NewGuid():N}@tenant.tn";

        await using var db = _fixture.CreateIdentityContext();
        var now = DateTimeOffset.UtcNow;
        db.Users.AddRange(
            new User(adminId, tenantId, adminEmail, hasher.HashPassword(null!, password), UserRole.Admin, now, true),
            new User(acctId, tenantId, acctEmail, hasher.HashPassword(null!, password), UserRole.Accountant, now, true),
            new User(auditorId, tenantId, auditorEmail, hasher.HashPassword(null!, password), UserRole.Auditor, now, true));
        await db.SaveChangesAsync();

        return (tenantId, adminEmail, acctEmail, auditorEmail, adminId, acctId, password);
    }

    private static async Task<string> LoginAsync(HttpClient client, string email, string password)
    {
        var resp = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, password));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        return (await resp.Content.ReadFromJsonAsync<LoginResponse>())!.AccessToken;
    }

    private static object SampleDraftBody(string customerName) => new
    {
        issueDate = "2026-05-10",
        customer = new
        {
            name = customerName,
            address = "10 Avenue Habib Bourguiba, Tunis",
            matriculeFiscal = "7654321/B/B/M/000"
        },
        lines = new[]
        {
            new
            {
                description = "Prestation",
                quantity = 2.000m,
                unitPriceExclTax = 100.000m,
                vatRate = 0.19m
            }
        }
    };

    private static async Task<(Guid InvoiceId, string Number)> CreateIssuedAndSignedInvoiceAsync(HttpClient client, string customerName)
    {
        var create = await client.PostAsJsonAsync("/api/v1/invoices", SampleDraftBody(customerName));
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var draft = (await create.Content.ReadFromJsonAsync<InvoiceDetailResponse>())!;

        var issue = await client.PostAsync($"/api/v1/invoices/{draft.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, issue.StatusCode);
        var issued = (await issue.Content.ReadFromJsonAsync<InvoiceDetailResponse>())!;

        var sign = await client.PostAsync($"/api/v1/invoices/{draft.Id}/sign", null);
        Assert.Equal(HttpStatusCode.OK, sign.StatusCode);

        return (draft.Id, issued.Number!);
    }

    private async Task DeferOtherTenantsPendingRowsAsync(Guid targetTenantId)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE submission.submissions SET next_attempt_at = NOW() + interval '1 day' WHERE tenant_id <> @t AND state IN (1, 2);";
        cmd.Parameters.AddWithValue("@t", targetTenantId);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task MakePendingRowDueNowAsync(Guid invoiceId)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "UPDATE submission.submissions SET next_attempt_at = NOW() - interval '1 second' WHERE invoice_id = @id;";
        cmd.Parameters.AddWithValue("@id", invoiceId);
        await cmd.ExecuteNonQueryAsync();
    }

    private sealed class ScriptedMockTtnGatewayClient(ConcurrentDictionary<string, Queue<GatewaySubmitOutcome>> scripts) : IMockTtnGatewayClient
    {
        public Task<GatewaySubmitOutcome> SubmitAsync(
            Guid submissionId,
            byte[] signedXmlBytes,
            CancellationToken cancellationToken = default)
        {
            var xml = Encoding.UTF8.GetString(signedXmlBytes);
            var start = xml.IndexOf("<number>", StringComparison.Ordinal) + "<number>".Length;
            var end = xml.IndexOf("</number>", StringComparison.Ordinal);
            var number = xml[start..end];

            if (!scripts.TryGetValue(number, out var queue) || queue.Count == 0)
            {
                throw new InvalidOperationException($"No scripted gateway outcome remaining for invoice '{number}'.");
            }

            var next = queue.Dequeue();
            if (next.Kind == GatewayOutcomeKind.Accepted200)
            {
                var docSha = Convert.ToHexStringLower(SHA256.HashData(signedXmlBytes));
                next = next with { DocumentSha256 = docSha };
            }

            return Task.FromResult(next);
        }
    }

    private sealed class DeterministicTestReceiptVerifier : IMockTtnReceiptVerifier
    {
        public Task<ReceiptVerificationResult> VerifyAsync(
            string compactReceipt,
            string expectedDocumentSha256,
            DateTimeOffset signedAt,
            CancellationToken cancellationToken = default)
            => Task.FromResult(ReceiptVerificationResult.Valid(
                registrationReference: "MOCK-AABBCCDDEEFF0011",
                documentSha256: expectedDocumentSha256,
                registeredAt: signedAt.AddSeconds(1),
                gatewayKeyId: "mock-test-key-v0"));
    }
}
