namespace TunisiaEInvoicing.Submission.IntegrationTests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Npgsql;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.MockTtnGateway;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Submission;
using TunisiaEInvoicing.Modules.Submission.Contracts;
using TunisiaEInvoicing.Modules.Submission.Persistence;
using Xunit;

[Collection(SubmissionPostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class SubmissionIntegrationTests
{
    private readonly SubmissionPostgresFixture _fixture;

    public SubmissionIntegrationTests(SubmissionPostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private async Task<Guid> CreateSignedInvoiceAsync(
        ServiceProvider sp,
        TenantId tenantId,
        int? seedLastSequenceBeforeIssue = null,
        DateOnly? issueDateOverride = null)
    {
        var issueDate = issueDateOverride ?? new DateOnly(2026, 12, 4);

        if (seedLastSequenceBeforeIssue is { } lastSeq)
        {
            await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
INSERT INTO invoicing.number_sequences (tenant_id, series, fiscal_year, last_value)
VALUES (@t, 'FAC', @yr, @val)
ON CONFLICT (tenant_id, series, fiscal_year) DO UPDATE SET last_value = EXCLUDED.last_value;";
            cmd.Parameters.AddWithValue("@t", tenantId.Value);
            cmd.Parameters.AddWithValue("@yr", issueDate.Year);
            cmd.Parameters.AddWithValue("@val", lastSeq);
            await cmd.ExecuteNonQueryAsync();
        }

        Guid invoiceId;
        await using (var s0 = sp.CreateAsyncScope())
        {
            s0.ServiceProvider.GetRequiredService<BackgroundTenantContext>().SetTenant(tenantId);
            var profiles = s0.ServiceProvider.GetRequiredService<ITenantProfileService>();
            var current = await profiles.GetCurrentAsync();
            if (current is null)
            {
                await profiles.UpsertCurrentAsync(new UpsertTenantProfileCommand(
                    "Submission Test Supplier SARL",
                    "1234567/A/A/M/000",
                    "10 Rue de Tunis",
                    null));
            }
        }

        await using (var s1 = sp.CreateAsyncScope())
        {
            s1.ServiceProvider.GetRequiredService<BackgroundTenantContext>().SetTenant(tenantId);
            var appService = s1.ServiceProvider.GetRequiredService<IInvoiceApplicationService>();
            var created = await appService.CreateDraftAsync(new CreateDraftInvoiceCommand(
                IssueDate: issueDate,
                Customer: new InvoiceCustomerCommand("Client Submission SARL", "Tunis", "7654321/B/B/M/000"),
                Lines: [new InvoiceLineCommand("IT Consulting", 2m, 100.000m, 0.19m)]));
            invoiceId = created.Invoice.Id;
        }

        await using (var s2 = sp.CreateAsyncScope())
        {
            s2.ServiceProvider.GetRequiredService<BackgroundTenantContext>().SetTenant(tenantId);
            var issueService = s2.ServiceProvider.GetRequiredService<IIssueInvoiceService>();
            var res = await issueService.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, invoiceId));
            Assert.True(res.IsSuccess, res.Error);
        }

        await using (var s3 = sp.CreateAsyncScope())
        {
            s3.ServiceProvider.GetRequiredService<BackgroundTenantContext>().SetTenant(tenantId);
            var signService = s3.ServiceProvider.GetRequiredService<ISignInvoiceService>();
            await signService.SignAsync(invoiceId);
        }

        return invoiceId;
    }

    private static async Task<SubmissionEnqueueResultDto> EnqueueAsync(
        ServiceProvider sp,
        TenantId tenantId,
        Guid invoiceId)
    {
        await using var scope = sp.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<BackgroundTenantContext>().SetTenant(tenantId);
        var svc = scope.ServiceProvider.GetRequiredService<ISubmissionService>();
        return await svc.EnqueueAsync(invoiceId);
    }

    private static async Task<SubmissionStatusDto?> GetStatusAsync(
        ServiceProvider sp,
        TenantId tenantId,
        Guid invoiceId)
    {
        await using var scope = sp.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<BackgroundTenantContext>().SetTenant(tenantId);
        var svc = scope.ServiceProvider.GetRequiredService<ISubmissionService>();
        return await svc.GetStatusAsync(invoiceId);
    }

    [Fact]
    public async Task EnqueueAsync_SignedInvoice_AtomicallyUpdatesInvoiceToSubmitted_InsertsPendingRow_AndRespectsTenantIsolation()
    {
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        await using var sp = _fixture.BuildServiceProvider(clock);
        var tenantA = TenantId.New();
        var tenantB = TenantId.New();

        var invoiceId = await CreateSignedInvoiceAsync(sp, tenantA);
        var queued = await EnqueueAsync(sp, tenantA, invoiceId);

        Assert.NotEqual(Guid.Empty, queued.SubmissionId);
        Assert.Equal(invoiceId, queued.InvoiceId);
        Assert.Equal("Pending", queued.State);

        var statusA = await GetStatusAsync(sp, tenantA, invoiceId);
        Assert.NotNull(statusA);
        Assert.Equal("Pending", statusA!.State);

        // Tenant B cannot see Tenant A's submission row
        var statusB = await GetStatusAsync(sp, tenantB, invoiceId);
        Assert.Null(statusB);

        // Enqueueing a second time fails with submission.already_submitted
        await using var scopeA2 = sp.CreateAsyncScope();
        scopeA2.ServiceProvider.GetRequiredService<BackgroundTenantContext>().SetTenant(tenantA);
        var ex = await Assert.ThrowsAsync<SubmissionAlreadySubmittedException>(
            () => scopeA2.ServiceProvider.GetRequiredService<ISubmissionService>().EnqueueAsync(invoiceId));
        Assert.Equal("submission.already_submitted", ex.Code);
    }

    [Fact]
    public async Task EnqueueAsync_WhenPostSaveAuditFails_RollsBackBothInvoiceStatusAndSubmissionRow()
    {
        // Mutation proof (f) target: forcing failure right before commit leaves neither Submitted nor submission row.
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        await using var sp = _fixture.BuildServiceProvider(clock);
        var tenantId = TenantId.New();
        var invoiceId = await CreateSignedInvoiceAsync(sp, tenantId);

        var failingAudit = new FailOnSubmissionQueuedAuditWriter();
        await using var spFaulted = _fixture.BuildServiceProvider(clock, services =>
        {
            services.RemoveAll<IAuditLogWriter>();
            services.AddScoped<IAuditLogWriter>(_ => failingAudit);
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() => EnqueueAsync(spFaulted, tenantId, invoiceId));

        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT status, submitted_at FROM invoicing.invoices WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal((short)3, r.GetInt16(0)); // Signed (3)
            Assert.True(r.IsDBNull(1));
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM submission.submissions WHERE invoice_id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            Assert.Equal(0L, Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public async Task EnqueueAsync_LegacySignedWithoutSignerIdentity_RefusesWithSignerIdentityMissing()
    {
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        await using var sp = _fixture.BuildServiceProvider(clock);
        var tenantId = TenantId.New();
        var legacyInvoiceId = Guid.NewGuid();

        // Seed a legacy Signed row (status = 3, bytes present, signer_certificate_thumbprint NULL)
        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
INSERT INTO invoicing.invoices (
    id, tenant_id, kind, status, number, issue_date, supplier_matricule_fiscal,
    customer_name, customer_address, total_excl_tax, total_vat, fiscal_stamp, total_payable,
    line_results, vat_summaries, content_hash, issued_at, signed_document_bytes, signed_at
) VALUES (
    @id, @tenant, 1, 3, @num, '2026-12-04', '1234567/A/A/M/000',
    'Legacy', 'Tunis', 100.000, 19.000, 1.000, 120.000,
    '[]'::jsonb, '[]'::jsonb, @hash, NOW(), '\x010203', NOW()
);";
            cmd.Parameters.AddWithValue("@id", legacyInvoiceId);
            cmd.Parameters.AddWithValue("@tenant", tenantId.Value);
            cmd.Parameters.AddWithValue("@num", $"FAC-2026-{Random.Shared.Next(100000, 999999)}");
            cmd.Parameters.AddWithValue("@hash", new string('a', 64));
            await cmd.ExecuteNonQueryAsync();
        }

        await using var scope = sp.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<BackgroundTenantContext>().SetTenant(tenantId);
        var svc = scope.ServiceProvider.GetRequiredService<ISubmissionService>();
        var ex = await Assert.ThrowsAsync<SubmissionSignerIdentityMissingException>(() => svc.EnqueueAsync(legacyInvoiceId));
        Assert.Equal("submission.signer_identity_missing", ex.Code);
    }

    [Fact]
    public async Task Worker_NormalInvoice_SubmitsVerifiesReceiptAndMarksInvoiceRegisteredAndSucceeded()
    {
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        await using var sp = _fixture.BuildServiceProvider(clock);
        var tenantId = TenantId.New();

        var invoiceId = await CreateSignedInvoiceAsync(sp, tenantId);
        await EnqueueAsync(sp, tenantId, invoiceId);

        var worker = sp.GetRequiredService<SubmissionWorker>();
        var count = await worker.ProcessSingleBatchAsync(CancellationToken.None);
        Assert.True(count >= 1);

        var status = await GetStatusAsync(sp, tenantId, invoiceId);
        Assert.NotNull(status);
        Assert.Equal("Succeeded", status!.State);

        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = @"
SELECT status, ttn_registration_reference, ttn_document_sha256, ttn_registered_at, ttn_receipt, ttn_gateway_key_id, ttn_rejection_code
FROM invoicing.invoices WHERE id = @id;";
        cmd.Parameters.AddWithValue("@id", invoiceId);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal((short)5, reader.GetInt16(0)); // Registered (5)
        Assert.Matches("^MOCK-[0-9A-Fa-f]{16}$", reader.GetString(1));
        Assert.Equal(64, reader.GetString(2).Length);
        Assert.False(reader.IsDBNull(3));
        Assert.Contains(".", reader.GetString(4), StringComparison.Ordinal);
        Assert.StartsWith("mock-ttn-", reader.GetString(5), StringComparison.Ordinal);
        Assert.True(reader.IsDBNull(6));
    }

    [Fact]
    public async Task Worker_WhenReceiptIsForgedOrTampered_DeadLettersAsSecurityEvent_AndLeavesInvoiceSubmitted()
    {
        // Mutation proof (a) target: tampered gateway 200 receipt must NEVER mark Registered.
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        await using var spSetup = _fixture.BuildServiceProvider(clock);
        var tenantId = TenantId.New();
        var invoiceId = await CreateSignedInvoiceAsync(spSetup, tenantId);
        await EnqueueAsync(spSetup, tenantId, invoiceId);

        await using var spTampered = _fixture.BuildServiceProvider(
            clock,
            gatewayHandlerFactory: () => new TamperReceiptDelegatingHandler());

        var worker = spTampered.GetRequiredService<SubmissionWorker>();
        await worker.ProcessSingleBatchAsync(CancellationToken.None);

        var sub = await GetStatusAsync(spTampered, tenantId, invoiceId);
        Assert.NotNull(sub);
        Assert.Equal("DeadLettered", sub!.State);
        Assert.Equal("submission.receipt_invalid", sub.LastErrorCode);

        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT status, ttn_registration_reference, ttn_receipt FROM invoicing.invoices WHERE id = @id;";
        cmd.Parameters.AddWithValue("@id", invoiceId);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal((short)4, reader.GetInt16(0)); // Submitted (4)
        Assert.True(reader.IsDBNull(1));
        Assert.True(reader.IsDBNull(2));
    }

    [Fact]
    public async Task Worker_Suffix9999_MarksInvoiceRejected_AndSubmissionRejected()
    {
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        await using var sp = _fixture.BuildServiceProvider(clock);
        var tenantId = TenantId.New();

        var invoiceId = await CreateSignedInvoiceAsync(sp, tenantId, seedLastSequenceBeforeIssue: 9998);
        await EnqueueAsync(sp, tenantId, invoiceId);

        var worker = sp.GetRequiredService<SubmissionWorker>();
        await worker.ProcessSingleBatchAsync(CancellationToken.None);

        var sub = await GetStatusAsync(sp, tenantId, invoiceId);
        Assert.NotNull(sub);
        Assert.Equal("Rejected", sub!.State);
        Assert.Equal("mock_ttn.rejected_invalid_supplier", sub.LastErrorCode);

        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT status, ttn_rejection_code, ttn_receipt FROM invoicing.invoices WHERE id = @id;";
        cmd.Parameters.AddWithValue("@id", invoiceId);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal((short)6, reader.GetInt16(0)); // Rejected (6)
        Assert.Equal("mock_ttn.rejected_invalid_supplier", reader.GetString(1));
        Assert.True(reader.IsDBNull(2));
    }

    [Fact]
    public async Task Worker_Suffix9998_RetriesTwiceWithBackoffUsingTimeProvider_ThenSucceedsOnThirdAttempt()
    {
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        await using var sp = _fixture.BuildServiceProvider(clock, jitterSample: 1.0);
        var tenantId = TenantId.New();

        var invoiceId = await CreateSignedInvoiceAsync(sp, tenantId, seedLastSequenceBeforeIssue: 9997);
        await EnqueueAsync(sp, tenantId, invoiceId);

        var worker = sp.GetRequiredService<SubmissionWorker>();

        // Attempt 1 -> 503 -> nextAttempt = T + 5s
        await worker.ProcessSingleBatchAsync(CancellationToken.None);
        var after1 = await GetStatusAsync(sp, tenantId, invoiceId);
        Assert.Equal("Pending", after1!.State);
        Assert.Equal(1, after1.AttemptCount);
        Assert.Equal(clock.GetUtcNow().AddSeconds(5), after1.NextAttemptAt);

        // Before 5s elapsed -> not claimed
        clock.AdvanceBy(TimeSpan.FromSeconds(4));
        Assert.Equal(0, await worker.ProcessSingleBatchAsync(CancellationToken.None));

        // At 5s elapsed -> Attempt 2 -> 503 -> nextAttempt = T + 10s
        clock.AdvanceBy(TimeSpan.FromSeconds(1));
        await worker.ProcessSingleBatchAsync(CancellationToken.None);
        var after2 = await GetStatusAsync(sp, tenantId, invoiceId);
        Assert.Equal("Pending", after2!.State);
        Assert.Equal(2, after2.AttemptCount);
        Assert.Equal(clock.GetUtcNow().AddSeconds(10), after2.NextAttemptAt);

        // At +10s -> Attempt 3 -> 200 -> Registered + Succeeded
        clock.AdvanceBy(TimeSpan.FromSeconds(10));
        await worker.ProcessSingleBatchAsync(CancellationToken.None);
        var after3 = await GetStatusAsync(sp, tenantId, invoiceId);
        Assert.Equal("Succeeded", after3!.State);

        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM audit.audit_logs WHERE tenant_id = @t AND entity_id = @id AND action = 'SubmissionAttemptFailed';";
        cmd.Parameters.AddWithValue("@t", tenantId.Value);
        cmd.Parameters.AddWithValue("@id", invoiceId.ToString());
        Assert.Equal(2L, Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Worker_Suffix9996_HonoursRetryAfterAndDeadLettersAfterMaxAttempts6()
    {
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        await using var sp = _fixture.BuildServiceProvider(clock, maxAttempts: 6, jitterSample: 0.0);
        var tenantId = TenantId.New();

        var invoiceId = await CreateSignedInvoiceAsync(sp, tenantId, seedLastSequenceBeforeIssue: 9995);
        await EnqueueAsync(sp, tenantId, invoiceId);

        var worker = sp.GetRequiredService<SubmissionWorker>();

        for (var attempt = 1; attempt <= 5; attempt++)
        {
            await worker.ProcessSingleBatchAsync(CancellationToken.None);
            var st = await GetStatusAsync(sp, tenantId, invoiceId);
            Assert.Equal("Pending", st!.State);
            Assert.Equal(attempt, st.AttemptCount);
            // Retry-After: 1 honoured even when jitter sample is 0.0
            Assert.Equal(clock.GetUtcNow().AddSeconds(1), st.NextAttemptAt);
            clock.AdvanceBy(TimeSpan.FromSeconds(1));
        }

        // 6th attempt reaches MaxAttempts -> DeadLettered
        await worker.ProcessSingleBatchAsync(CancellationToken.None);
        var dead = await GetStatusAsync(sp, tenantId, invoiceId);
        Assert.Equal("DeadLettered", dead!.State);
        Assert.Equal(6, dead.AttemptCount);
        Assert.Equal("mock_ttn.rate_limited", dead.LastErrorCode);

        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT status FROM invoicing.invoices WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            Assert.Equal((short)4, Convert.ToInt16(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture)); // Submitted (4)
        }
    }

    [Fact]
    public async Task Worker_Suffix9997TimeoutAndSimulatedCrashBetweenGateway200AndCommit_ReusesSameIdempotencyKey_NoSecondRegistration()
    {
        // Mutation proof (d) target:
        // 1) Gateway processes 9997 -> client times out (500ms < 4000ms).
        // 2) Lease expires -> retry reuses the same Idempotency-Key -> Mock replays 200.
        // 3) First replay crashes between gateway 200 and DB commit -> second retry reuses SAME key again -> ZERO duplicate registration!
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        var probeHandler = new RecordingGatewayProbeHandler();

        await using var spTimeout = _fixture.BuildServiceProvider(
            clock,
            gatewayHandlerFactory: () => probeHandler,
            attemptTimeoutMs: 350,
            jitterSample: 0.0);

        var tenantId = TenantId.New();
        var invoiceId = await CreateSignedInvoiceAsync(spTimeout, tenantId, seedLastSequenceBeforeIssue: 9996);
        var queued = await EnqueueAsync(spTimeout, tenantId, invoiceId);

        // Attempt 1: suffix 9997 times out after gateway stored Registered
        var worker1 = spTimeout.GetRequiredService<SubmissionWorker>();
        await worker1.ProcessSingleBatchAsync(CancellationToken.None);

        var afterTimeout = await GetStatusAsync(spTimeout, tenantId, invoiceId);
        Assert.Equal("Pending", afterTimeout!.State);
        Assert.Equal(1, afterTimeout.AttemptCount);
        Assert.Equal([queued.SubmissionId.ToString("D")], probeHandler.SentIdempotencyKeys.ToArray());

        // Attempt 2: longer client timeout receives replayed 200, then simulated crash throws BEFORE DB commit
        clock.AdvanceBy(TimeSpan.FromSeconds(1));
        var probeHandler2 = new RecordingGatewayProbeHandler();
        await using var spCrash = _fixture.BuildServiceProvider(
            clock,
            configureOverrides: services =>
            {
                var innerDescriptor = services.Single(d => d.ServiceType == typeof(IInvoiceSubmissionStateService));
                services.Remove(innerDescriptor);
                services.AddScoped<IInvoiceSubmissionStateService>(spInner =>
                {
                    var real = (IInvoiceSubmissionStateService)ActivatorUtilities.CreateInstance(
                        spInner,
                        innerDescriptor.ImplementationType!);
                    return new CrashOnMarkRegisteredDecorator(real);
                });
            },
            gatewayHandlerFactory: () => probeHandler2,
            attemptTimeoutMs: 5000);

        var worker2 = spCrash.GetRequiredService<SubmissionWorker>();
        await worker2.ProcessSingleBatchAsync(CancellationToken.None);

        // Because commit threw, DB still has invoice Submitted and submission InFlight with 2-min lease
        var afterCrash = await GetStatusAsync(spCrash, tenantId, invoiceId);
        Assert.Equal("InFlight", afterCrash!.State);
        Assert.True(probeHandler2.ReplayedCount == 1);

        // Attempt 3: advance past 2-minute lease -> worker reclaims InFlight row, sends SAME Idempotency-Key, commits Registered!
        clock.AdvanceBy(TimeSpan.FromMinutes(3));
        var probeHandler3 = new RecordingGatewayProbeHandler();
        await using var spRecover = _fixture.BuildServiceProvider(
            clock,
            gatewayHandlerFactory: () => probeHandler3,
            attemptTimeoutMs: 5000);

        var worker3 = spRecover.GetRequiredService<SubmissionWorker>();
        await worker3.ProcessSingleBatchAsync(CancellationToken.None);

        var afterRecover = await GetStatusAsync(spRecover, tenantId, invoiceId);
        Assert.Equal("Succeeded", afterRecover!.State);
        Assert.Equal(1, probeHandler3.ReplayedCount);
        Assert.Equal(probeHandler2.RegistrationReferences[0], probeHandler3.RegistrationReferences[0]);
    }

    [Fact]
    public async Task Worker_PreSendSignatureInvalid_DeadLettersWithoutCallingGateway()
    {
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        var probe = new RecordingGatewayProbeHandler();
        await using var sp = _fixture.BuildServiceProvider(clock, gatewayHandlerFactory: () => probe);
        var tenantId = TenantId.New();
        var bogusInvoiceId = Guid.NewGuid();

        // Seed Signed row with corrupted signed XML bytes + persisted 64-hex thumbprint
        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
INSERT INTO invoicing.invoices (
    id, tenant_id, kind, status, number, issue_date, supplier_matricule_fiscal,
    customer_name, customer_address, total_excl_tax, total_vat, fiscal_stamp, total_payable,
    line_results, vat_summaries, content_hash, issued_at,
    signed_document_bytes, signed_at, signer_certificate_thumbprint, signer_kind
) VALUES (
    @id, @tenant, 1, 3, @num, '2026-12-04', '1234567/A/A/M/000',
    'BadSig', 'Tunis', 100.000, 19.000, 1.000, 120.000,
    '[]'::jsonb, '[]'::jsonb, @hash, NOW(),
    @badXml, NOW(), @thumb, 'Issuer'
);";
            cmd.Parameters.AddWithValue("@id", bogusInvoiceId);
            cmd.Parameters.AddWithValue("@tenant", tenantId.Value);
            cmd.Parameters.AddWithValue("@num", $"FAC-2026-{Random.Shared.Next(100000, 999999)}");
            cmd.Parameters.AddWithValue("@hash", new string('a', 64));
            cmd.Parameters.AddWithValue("@badXml", Encoding.UTF8.GetBytes("<PlaceholderTeifInvoice xmlns=\"urn:example:einvoicing:placeholder:v0\"/>"));
            cmd.Parameters.AddWithValue("@thumb", new string('F', 64));
            await cmd.ExecuteNonQueryAsync();
        }

        await EnqueueAsync(sp, tenantId, bogusInvoiceId);
        var worker = sp.GetRequiredService<SubmissionWorker>();
        await worker.ProcessSingleBatchAsync(CancellationToken.None);

        var st = await GetStatusAsync(sp, tenantId, bogusInvoiceId);
        Assert.Equal("DeadLettered", st!.State);
        Assert.Equal("submission.signature_invalid", st.LastErrorCode);
        Assert.Empty(probe.SentIdempotencyKeys);
    }

    [Fact]
    public async Task Worker_ConcurrentBatchesWithForUpdateSkipLocked_NeverDoubleClaimsOrProcessesSameRowTwice()
    {
        await DeferPendingRowsAsync();
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        var probe = new RecordingGatewayProbeHandler();
        await using var sp1 = _fixture.BuildServiceProvider(clock, gatewayHandlerFactory: () => probe);
        await using var sp2 = _fixture.BuildServiceProvider(clock);

        var tenantA = TenantId.New();
        var tenantB = TenantId.New();
        var inv1 = await CreateSignedInvoiceAsync(sp1, tenantA);
        var inv2 = await CreateSignedInvoiceAsync(sp1, tenantB);
        var inv3 = await CreateSignedInvoiceAsync(sp1, tenantA);

        await EnqueueAsync(sp1, tenantA, inv1);
        await EnqueueAsync(sp1, tenantB, inv2);
        await EnqueueAsync(sp1, tenantA, inv3);

        var w1 = sp1.GetRequiredService<SubmissionWorker>();
        var w2 = sp2.GetRequiredService<SubmissionWorker>();

        var results = await Task.WhenAll(
            w1.ProcessSingleBatchAsync(CancellationToken.None),
            w2.ProcessSingleBatchAsync(CancellationToken.None));

        Assert.Equal(3, results[0] + results[1]);

        foreach (var (t, id) in new[] { (tenantA, inv1), (tenantB, inv2), (tenantA, inv3) })
        {
            var status = await GetStatusAsync(sp1, t, id);
            Assert.NotNull(status);
            Assert.Equal("Succeeded", status!.State);
        }
    }

    private sealed class FailOnSubmissionQueuedAuditWriter : IAuditLogWriter
    {
        public Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            if (string.Equals(entry.Action, "InvoiceSubmissionQueued", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Injected enqueue failure before commit.");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class TamperReceiptDelegatingHandler : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => await TamperReceiptAsync(await base.SendAsync(request, cancellationToken), cancellationToken);

        internal static async Task<HttpResponseMessage> TamperReceiptAsync(
            HttpResponseMessage resp,
            CancellationToken cancellationToken)
        {
            if (!resp.IsSuccessStatusCode)
            {
                return resp;
            }

            var raw = await resp.Content.ReadAsStringAsync(cancellationToken);
            using var doc = JsonDocument.Parse(raw);
            var origReceipt = doc.RootElement.GetProperty("receipt").GetString()!;
            var parts = origReceipt.Split('.');
            var corruptedSig = (parts[2][0] == 'A' ? 'B' : 'A') + parts[2][1..];
            var tamperedPayload = JsonSerializer.Serialize(new
            {
                registrationReference = doc.RootElement.GetProperty("registrationReference").GetString(),
                documentSha256 = doc.RootElement.GetProperty("documentSha256").GetString(),
                registeredAt = doc.RootElement.GetProperty("registeredAt").GetString(),
                receipt = $"{parts[0]}.{parts[1]}.{corruptedSig}"
            });

            resp.Content = new StringContent(tamperedPayload, Encoding.UTF8, "application/json");
            return resp;
        }
    }

    private sealed class RecordingGatewayProbeHandler : DelegatingHandler
    {
        public ConcurrentQueue<string> SentIdempotencyKeys { get; } = new();
        public List<string> RegistrationReferences { get; } = [];
        public int ReplayedCount { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Headers.TryGetValues("Idempotency-Key", out var keys))
            {
                SentIdempotencyKeys.Enqueue(keys.First());
            }

            var response = await base.SendAsync(request, cancellationToken);
            if (response.Headers.TryGetValues("Idempotent-Replayed", out var replayed) &&
                string.Equals(replayed.FirstOrDefault(), "true", StringComparison.OrdinalIgnoreCase))
            {
                ReplayedCount++;
            }

            if (response.StatusCode == HttpStatusCode.OK)
            {
                var body = await response.Content.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("registrationReference", out var reg))
                {
                    RegistrationReferences.Add(reg.GetString()!);
                }

                // Restore buffered content for downstream client consumption.
                response.Content = new StringContent(body, Encoding.UTF8, "application/json");
            }

            return response;
        }
    }

    private sealed class CrashOnMarkRegisteredDecorator(IInvoiceSubmissionStateService inner) : IInvoiceSubmissionStateService
    {
        public Task<SignedInvoiceSubmissionDocumentDto?> GetSignedDocumentForSubmissionAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => inner.GetSignedDocumentForSubmissionAsync(invoiceId, cancellationToken);

        public Task<string?> GetInvoiceStatusAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => inner.GetInvoiceStatusAsync(invoiceId, cancellationToken);

        public Task MarkSubmittedAsync(Guid invoiceId, DateTimeOffset submittedAt, CancellationToken cancellationToken = default)
            => inner.MarkSubmittedAsync(invoiceId, submittedAt, cancellationToken);

        public Task MarkRegisteredAsync(RegisterInvoiceReceiptCommand command, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Simulated process crash right after gateway 200 response.");

        public Task MarkRejectedAsync(RejectInvoiceSubmissionCommand command, CancellationToken cancellationToken = default)
            => inner.MarkRejectedAsync(command, cancellationToken);

        public Task<InvoiceSubmissionProjectionDto?> GetSubmissionProjectionAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => inner.GetSubmissionProjectionAsync(invoiceId, cancellationToken);

        public Task<InvoiceRegistrationReceiptDto?> GetRegistrationReceiptAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => inner.GetRegistrationReceiptAsync(invoiceId, cancellationToken);
    }

    private async Task DeferPendingRowsAsync(Guid? invoiceId = null)
    {
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = invoiceId.HasValue
            ? @"
UPDATE submission.submissions
SET state = 1,
    lease_expires_at = NULL,
    claim_token = NULL,
    next_attempt_at = NOW() + INTERVAL '365 days'
WHERE invoice_id = @id AND state IN (1, 2);"
            : @"
UPDATE submission.submissions
SET state = 1,
    lease_expires_at = NULL,
    claim_token = NULL,
    next_attempt_at = NOW() + INTERVAL '365 days'
WHERE state IN (1, 2) AND next_attempt_at <= NOW() + INTERVAL '1 hour';";
        if (invoiceId.HasValue)
        {
            cmd.Parameters.AddWithValue("@id", invoiceId.Value);
        }

        await cmd.ExecuteNonQueryAsync();
    }

    [Theory]
    [InlineData("200_VALID", "Succeeded", null, 1, (short)5, "InvoiceRegistered")]
    [InlineData("200_TAMPERED_RECEIPT", "DeadLettered", "submission.receipt_invalid", 1, (short)4, "SubmissionDeadLettered")]
    [InlineData("200_NON_JSON", "DeadLettered", "submission.response_invalid", 1, (short)4, "SubmissionDeadLettered")]
    [InlineData("200_MISSING_FIELDS", "DeadLettered", "submission.response_invalid", 1, (short)4, "SubmissionDeadLettered")]
    [InlineData("200_OVERSIZED", "DeadLettered", "submission.response_invalid", 1, (short)4, "SubmissionDeadLettered")]
    [InlineData("422_VALID", "Rejected", "mock_ttn.rejected_invalid_supplier", 1, (short)6, "InvoiceRejected")]
    [InlineData("422_MALFORMED", "DeadLettered", "submission.response_invalid", 1, (short)4, "SubmissionDeadLettered")]
    [InlineData("422_BAD_CODE_REGEX", "DeadLettered", "submission.response_invalid", 1, (short)4, "SubmissionDeadLettered")]
    [InlineData("401_UNAUTH", "DeadLettered", "submission.gateway_auth_failed", 1, (short)4, "SubmissionDeadLettered")]
    [InlineData("403_FORBIDDEN", "DeadLettered", "submission.gateway_auth_failed", 1, (short)4, "SubmissionDeadLettered")]
    [InlineData("302_REDIRECT", "DeadLettered", "submission.gateway_protocol_error", 1, (short)4, "SubmissionDeadLettered")]
    [InlineData("400_BAD_REQUEST", "DeadLettered", "submission.gateway_protocol_error", 1, (short)4, "SubmissionDeadLettered")]
    [InlineData("404_NOT_FOUND", "DeadLettered", "submission.gateway_protocol_error", 1, (short)4, "SubmissionDeadLettered")]
    [InlineData("405_METHOD_NOT_ALLOWED", "DeadLettered", "submission.gateway_protocol_error", 1, (short)4, "SubmissionDeadLettered")]
    [InlineData("413_TOO_LARGE", "DeadLettered", "submission.gateway_protocol_error", 1, (short)4, "SubmissionDeadLettered")]
    [InlineData("415_UNSUPPORTED_MEDIA", "DeadLettered", "submission.gateway_protocol_error", 1, (short)4, "SubmissionDeadLettered")]
    [InlineData("408_TIMEOUT_STATUS", "Pending", "submission.gateway_http_408", 1, (short)4, "SubmissionAttemptFailed")]
    [InlineData("425_TOO_EARLY", "Pending", "submission.gateway_http_425", 1, (short)4, "SubmissionAttemptFailed")]
    [InlineData("429_RETRY_AFTER", "Pending", "submission.gateway_http_429", 1, (short)4, "SubmissionAttemptFailed")]
    [InlineData("500_INTERNAL", "Pending", "submission.gateway_http_500", 1, (short)4, "SubmissionAttemptFailed")]
    [InlineData("503_UNAVAILABLE", "Pending", "submission.gateway_http_503", 1, (short)4, "SubmissionAttemptFailed")]
    [InlineData("TIMEOUT", "Pending", "submission.gateway_timeout", 1, (short)4, "SubmissionAttemptFailed")]
    [InlineData("CONNECTION_ERROR", "Pending", "submission.gateway_unavailable", 1, (short)4, "SubmissionAttemptFailed")]
    public async Task Worker_ClassifiesAllGatewayResponsesAccordingToTable_Theory(
        string scenarioKey,
        string expectedSubmissionState,
        string? expectedErrorCode,
        int expectedAttemptCount,
        short expectedInvoiceStatus,
        string expectedAuditAction)
    {
        await DeferPendingRowsAsync();
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        await using var sp = _fixture.BuildServiceProvider(
            clock,
            gatewayHandlerFactory: () => new ClassificationScenarioHandler(scenarioKey),
            attemptTimeoutMs: scenarioKey == "TIMEOUT" ? 80 : 10_000,
            jitterSample: 0.0);

        var tenantId = TenantId.New();
        var invoiceId = await CreateSignedInvoiceAsync(sp, tenantId);
        await EnqueueAsync(sp, tenantId, invoiceId);

        var worker = sp.GetRequiredService<SubmissionWorker>();
        try
        {
            await worker.ProcessSingleBatchAsync(CancellationToken.None);

            var status = await GetStatusAsync(sp, tenantId, invoiceId);
            Assert.NotNull(status);
            Assert.Equal(expectedSubmissionState, status!.State);
            Assert.Equal(expectedErrorCode, status.LastErrorCode);
            Assert.Equal(expectedAttemptCount, status.AttemptCount);

            if (scenarioKey == "429_RETRY_AFTER")
            {
                Assert.Equal(clock.GetUtcNow().AddSeconds(30), status.NextAttemptAt);
            }

            await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
            await conn.OpenAsync();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT status FROM invoicing.invoices WHERE id = @id;";
                cmd.Parameters.AddWithValue("@id", invoiceId);
                Assert.Equal(expectedInvoiceStatus, Convert.ToInt16(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT action FROM audit.audit_logs WHERE tenant_id = @t AND entity_id = @id ORDER BY created_at ASC, id ASC;";
                cmd.Parameters.AddWithValue("@t", tenantId.Value);
                cmd.Parameters.AddWithValue("@id", invoiceId.ToString());
                var actions = new List<string>();
                await using var r = await cmd.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    actions.Add(r.GetString(0));
                }

                Assert.Contains(expectedAuditAction, actions);
            }
        }
        finally
        {
            if (expectedSubmissionState == "Pending")
            {
                await DeferPendingRowsAsync(invoiceId);
            }
        }
    }

    [Fact]
    public async Task Worker_MixedTenantBatchWithExceptionOnFirstTenant_DoesNotLeakTenantContextToSecondTenant()
    {
        await DeferPendingRowsAsync();
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        var tenantA = TenantId.New();
        var tenantB = TenantId.New();

        await using var spSetup = _fixture.BuildServiceProvider(clock);
        var invoiceA = await CreateSignedInvoiceAsync(spSetup, tenantA);
        var invoiceB = await CreateSignedInvoiceAsync(spSetup, tenantB);

        try
        {
            await EnqueueAsync(spSetup, tenantA, invoiceA);
            clock.AdvanceBy(TimeSpan.FromMilliseconds(5));
            await EnqueueAsync(spSetup, tenantB, invoiceB);

            await using var spBatch = _fixture.BuildServiceProvider(
                clock,
                configureOverrides: services =>
                {
                    var innerDescriptor = services.Single(d => d.ServiceType == typeof(IInvoiceSubmissionStateService));
                    services.Remove(innerDescriptor);
                    services.AddScoped<IInvoiceSubmissionStateService>(spInner =>
                    {
                        var real = (IInvoiceSubmissionStateService)ActivatorUtilities.CreateInstance(
                            spInner,
                            innerDescriptor.ImplementationType!);
                        return new ThrowForSpecificInvoiceDecorator(real, invoiceA);
                    });
                });

            var worker = spBatch.GetRequiredService<SubmissionWorker>();
            var completed = await worker.ProcessSingleBatchAsync(CancellationToken.None);
            Assert.Equal(1, completed);

            var statusA = await GetStatusAsync(spBatch, tenantA, invoiceA);
            Assert.Equal("InFlight", statusA!.State);
            Assert.Equal(1, statusA.AttemptCount);

            var statusB = await GetStatusAsync(spBatch, tenantB, invoiceB);
            Assert.Equal("Succeeded", statusB!.State);
            Assert.Equal(1, statusB.AttemptCount);

            await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT status, tenant_id FROM invoicing.invoices WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceB);
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal((short)5, r.GetInt16(0));
            Assert.Equal(tenantB.Value, r.GetGuid(1));
        }
        finally
        {
            await DeferPendingRowsAsync(invoiceA);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Worker_PausedBeforeOutcomeWriteAfterLeaseReclaim_IsFencedAndAbandonsWithoutCorruptingWinner(bool workerASeesTransient)
    {
        await DeferPendingRowsAsync();
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        await using var spSetup = _fixture.BuildServiceProvider(clock);
        var tenantId = TenantId.New();
        var invoiceId = await CreateSignedInvoiceAsync(spSetup, tenantId);
        var queued = await EnqueueAsync(spSetup, tenantId, invoiceId);

        var hookA = new PauseOnceSubmissionWorkerHooks(queued.SubmissionId);
        var logCollectorA = new RecordingLoggerProvider();

        await using var spWorkerA = _fixture.BuildServiceProvider(
            clock,
            configureOverrides: services => services.AddSingleton<ILoggerProvider>(logCollectorA),
            gatewayHandlerFactory: workerASeesTransient ? () => new ClassificationScenarioHandler("503_UNAVAILABLE") : () => new RecordingGatewayProbeHandler(),
            workerHooks: hookA);

        await using var spWorkerB = _fixture.BuildServiceProvider(clock);

        var workerA = spWorkerA.GetRequiredService<SubmissionWorker>();
        var workerB = spWorkerB.GetRequiredService<SubmissionWorker>();

        var workerATask = workerA.ProcessSingleBatchAsync(CancellationToken.None);
        await hookA.Paused.WaitAsync(TimeSpan.FromSeconds(15));

        // Lease expires while Worker A is paused right before outcome write; Worker B reclaims and registers.
        clock.AdvanceBy(TimeSpan.FromMinutes(3));
        var bProcessed = await workerB.ProcessSingleBatchAsync(CancellationToken.None);
        Assert.Equal(1, bProcessed);

        var afterWinner = await GetStatusAsync(spWorkerB, tenantId, invoiceId);
        Assert.Equal("Succeeded", afterWinner!.State);
        Assert.Equal(2, afterWinner.AttemptCount);

        // Resume stalled Worker A; its fenced UPDATE must match 0 rows, roll back, and log submission.claim_lost.
        hookA.Release();
        await workerATask.WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Contains(logCollectorA.Messages, m => m.Contains("submission.claim_lost", StringComparison.Ordinal));

        var finalStatus = await GetStatusAsync(spWorkerB, tenantId, invoiceId);
        Assert.Equal("Succeeded", finalStatus!.State);
        Assert.Equal(2, finalStatus.AttemptCount);

        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT status FROM invoicing.invoices WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            Assert.Equal((short)5, Convert.ToInt16(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM submission.submissions WHERE id = @id AND claim_token IS NULL AND lease_expires_at IS NULL;";
            cmd.Parameters.AddWithValue("@id", queued.SubmissionId);
            Assert.Equal(1L, Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
SELECT
    COUNT(*) FILTER (WHERE action = 'InvoiceRegistered'),
    COUNT(*) FILTER (WHERE action = 'SubmissionAttemptFailed')
FROM audit.audit_logs
WHERE tenant_id = @t AND entity_id = @id;";
            cmd.Parameters.AddWithValue("@t", tenantId.Value);
            cmd.Parameters.AddWithValue("@id", invoiceId.ToString());
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal(1L, r.GetInt64(0));
            Assert.Equal(0L, r.GetInt64(1));
        }
    }

    [Fact]
    public async Task Worker_PoisonRowAndCrashLoops_AreBoundedByMaxAttemptsAndReapedAsDeadLettered()
    {
        await DeferPendingRowsAsync();
        // Case A: Always-throwing IInvoiceSubmissionStateService bounded by MaxAttempts = 3 and reaped as DeadLettered.
        var clockA = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        await using var spSetupA = _fixture.BuildServiceProvider(clockA, maxAttempts: 3);
        var tenantA = TenantId.New();
        var invPoison = await CreateSignedInvoiceAsync(spSetupA, tenantA);
        await EnqueueAsync(spSetupA, tenantA, invPoison);

        var poisonCallCount = 0;
        var gatewayProbeA = new RecordingGatewayProbeHandler();
        await using var spPoison = _fixture.BuildServiceProvider(
            clockA,
            configureOverrides: services =>
            {
                var innerDescriptor = services.Single(d => d.ServiceType == typeof(IInvoiceSubmissionStateService));
                services.Remove(innerDescriptor);
                services.AddScoped<IInvoiceSubmissionStateService>(_ => new AlwaysThrowingStateService(() => Interlocked.Increment(ref poisonCallCount)));
            },
            gatewayHandlerFactory: () => gatewayProbeA,
            maxAttempts: 3);

        var poisonWorker = spPoison.GetRequiredService<SubmissionWorker>();

        for (var attempt = 1; attempt <= 3; attempt++)
        {
            await poisonWorker.ProcessSingleBatchAsync(CancellationToken.None);
            var st = await GetStatusAsync(spPoison, tenantA, invPoison);
            Assert.Equal("InFlight", st!.State);
            Assert.Equal(attempt, st.AttemptCount);
            clockA.AdvanceBy(TimeSpan.FromMinutes(3));
        }

        var countBeforeReap = poisonCallCount;
        Assert.Equal(3, countBeforeReap);

        // Next cycle reaps poison row cleanly without invoking state service or gateway.
        await poisonWorker.ProcessSingleBatchAsync(CancellationToken.None);
        Assert.Equal(countBeforeReap, poisonCallCount);
        Assert.Empty(gatewayProbeA.SentIdempotencyKeys);

        var deadPoison = await GetStatusAsync(spPoison, tenantA, invPoison);
        Assert.Equal("DeadLettered", deadPoison!.State);
        Assert.Equal("submission.max_attempts_exceeded", deadPoison.LastErrorCode);
        Assert.Equal(3, deadPoison.AttemptCount);

        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM audit.audit_logs WHERE tenant_id = @t AND entity_id = @id AND action = 'SubmissionDeadLettered' AND details = 'submission.max_attempts_exceeded';";
            cmd.Parameters.AddWithValue("@t", tenantA.Value);
            cmd.Parameters.AddWithValue("@id", invPoison.ToString());
            Assert.Equal(1L, Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        }

        // Case B: Crash loop after gateway 200 bounded by MaxAttempts = 2 and reaped on 3rd cycle.
        var clockB = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        await using var spSetupB = _fixture.BuildServiceProvider(clockB, maxAttempts: 2);
        var tenantB = TenantId.New();
        var invCrash = await CreateSignedInvoiceAsync(spSetupB, tenantB);
        await EnqueueAsync(spSetupB, tenantB, invCrash);

        var gatewayProbeB = new RecordingGatewayProbeHandler();
        await using var spCrash = _fixture.BuildServiceProvider(
            clockB,
            configureOverrides: services =>
            {
                var innerDescriptor = services.Single(d => d.ServiceType == typeof(IInvoiceSubmissionStateService));
                services.Remove(innerDescriptor);
                services.AddScoped<IInvoiceSubmissionStateService>(spInner =>
                {
                    var real = (IInvoiceSubmissionStateService)ActivatorUtilities.CreateInstance(
                        spInner,
                        innerDescriptor.ImplementationType!);
                    return new CrashOnMarkRegisteredDecorator(real);
                });
            },
            gatewayHandlerFactory: () => gatewayProbeB,
            maxAttempts: 2);

        var crashWorker = spCrash.GetRequiredService<SubmissionWorker>();

        for (var attempt = 1; attempt <= 2; attempt++)
        {
            await crashWorker.ProcessSingleBatchAsync(CancellationToken.None);
            var st = await GetStatusAsync(spCrash, tenantB, invCrash);
            Assert.Equal("InFlight", st!.State);
            Assert.Equal(attempt, st.AttemptCount);
            clockB.AdvanceBy(TimeSpan.FromMinutes(3));
        }

        Assert.Equal(2, gatewayProbeB.SentIdempotencyKeys.Count);

        await crashWorker.ProcessSingleBatchAsync(CancellationToken.None);
        Assert.Equal(2, gatewayProbeB.SentIdempotencyKeys.Count);

        var deadCrash = await GetStatusAsync(spCrash, tenantB, invCrash);
        Assert.Equal("DeadLettered", deadCrash!.State);
        Assert.Equal("submission.max_attempts_exceeded", deadCrash.LastErrorCode);
        Assert.Equal(2, deadCrash.AttemptCount);
    }

    [Fact]
    public async Task Worker_WhenSignerCertificateExpiredBySubmissionTime_VerifiesAtSignedAtAndRegisters()
    {
        await DeferPendingRowsAsync();
        // Sign at t0 when dev cert is valid [t0 - 5m, t0 + 30d]; submit at t0 + 40d (past cert NotAfter).
        var t0 = DateTimeOffset.UtcNow.AddDays(-40);
        var clock = new MutableTestTimeProvider(t0);
        await using var sp = _fixture.BuildServiceProvider(clock);
        var tenantId = TenantId.New();

        var invoiceId = await CreateSignedInvoiceAsync(
            sp,
            tenantId,
            issueDateOverride: DateOnly.FromDateTime(t0.UtcDateTime));

        clock.AdvanceBy(TimeSpan.FromDays(40));

        await EnqueueAsync(sp, tenantId, invoiceId);
        var worker = sp.GetRequiredService<SubmissionWorker>();
        await worker.ProcessSingleBatchAsync(CancellationToken.None);

        var status = await GetStatusAsync(sp, tenantId, invoiceId);
        Assert.Equal("Succeeded", status!.State);

        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT status, ttn_registration_reference FROM invoicing.invoices WHERE id = @id;";
        cmd.Parameters.AddWithValue("@id", invoiceId);
        await using var r = await cmd.ExecuteReaderAsync();
        Assert.True(await r.ReadAsync());
        Assert.Equal((short)5, r.GetInt16(0));
        Assert.StartsWith("MOCK-", r.GetString(1), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Worker_WhenInvoiceStatusIsNotSubmitted_DeadLettersWithMismatchWithoutCallingGateway()
    {
        await DeferPendingRowsAsync();
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        var gatewayProbe = new RecordingGatewayProbeHandler();

        await using var sp = _fixture.BuildServiceProvider(
            clock,
            gatewayHandlerFactory: () => gatewayProbe);

        var tenantId = TenantId.New();
        var invoiceId = await CreateSignedInvoiceAsync(sp, tenantId);
        await EnqueueAsync(sp, tenantId, invoiceId);

        // Force the invoice out of Submitted (4) -> Rejected (6) via raw SQL (a legal transition permitted
        // by invoicing.prevent_invoice_tampering when rejected_at and ttn_rejection_code are set).
        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
UPDATE invoicing.invoices
SET status = 6,
    rejected_at = NOW(),
    ttn_rejection_code = 'test.forced_rejected'
WHERE id = @id AND tenant_id = @tenantId;";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            cmd.Parameters.AddWithValue("@tenantId", tenantId.Value);
            Assert.Equal(1, await cmd.ExecuteNonQueryAsync());
        }

        var worker = sp.GetRequiredService<SubmissionWorker>();
        await worker.ProcessSingleBatchAsync(CancellationToken.None);

        // Gateway MUST NOT be invoked when invoice status is not Submitted.
        Assert.Empty(gatewayProbe.SentIdempotencyKeys);

        var status = await GetStatusAsync(sp, tenantId, invoiceId);
        Assert.NotNull(status);
        Assert.Equal("DeadLettered", status!.State);
        Assert.Equal("submission.invoice_state_mismatch", status.LastErrorCode);

        // Invoice must remain untouched in Rejected (6) with original code, plus SubmissionDeadLettered audit entry recorded.
        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();

            await using var invCmd = conn.CreateCommand();
            invCmd.CommandText = "SELECT status, ttn_rejection_code FROM invoicing.invoices WHERE id = @id AND tenant_id = @tenantId;";
            invCmd.Parameters.AddWithValue("@id", invoiceId);
            invCmd.Parameters.AddWithValue("@tenantId", tenantId.Value);
            await using var r = await invCmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal((short)6, r.GetInt16(0));
            Assert.Equal("test.forced_rejected", r.GetString(1));
            await r.DisposeAsync();

            await using var auditCmd = conn.CreateCommand();
            auditCmd.CommandText = "SELECT COUNT(*) FROM audit.audit_logs WHERE tenant_id = @tenantId AND entity_id = @id AND action = 'SubmissionDeadLettered' AND details = 'submission.invoice_state_mismatch';";
            auditCmd.Parameters.AddWithValue("@tenantId", tenantId.Value);
            auditCmd.Parameters.AddWithValue("@id", invoiceId.ToString());
            Assert.Equal(1L, Convert.ToInt64(await auditCmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        }
    }

    private sealed class ClassificationScenarioHandler(string scenarioKey) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            switch (scenarioKey)
            {
                case "200_VALID":
                    return await base.SendAsync(request, cancellationToken);
                case "200_TAMPERED_RECEIPT":
                    return await TamperReceiptDelegatingHandler.TamperReceiptAsync(
                        await base.SendAsync(request, cancellationToken),
                        cancellationToken);
                case "200_NON_JSON":
                    return JsonResp(HttpStatusCode.OK, "{not-valid-json");
                case "200_MISSING_FIELDS":
                    return JsonResp(HttpStatusCode.OK, "{\"status\":\"Registered\"}");
                case "200_OVERSIZED":
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string('a', 65_537), Encoding.UTF8, "application/json") };
                case "422_VALID":
                    return JsonResp(HttpStatusCode.UnprocessableEntity, "{\"code\":\"mock_ttn.rejected_invalid_supplier\"}");
                case "422_MALFORMED":
                    return JsonResp(HttpStatusCode.UnprocessableEntity, "{not-json");
                case "422_BAD_CODE_REGEX":
                    return JsonResp(HttpStatusCode.UnprocessableEntity, "{\"code\":\"BAD CODE!\"}");
                case "401_UNAUTH":
                    return JsonResp(HttpStatusCode.Unauthorized, "{\"code\":\"unauthorized\"}");
                case "403_FORBIDDEN":
                    return JsonResp(HttpStatusCode.Forbidden, "{\"code\":\"forbidden\"}");
                case "302_REDIRECT":
                    {
                        var r = new HttpResponseMessage(HttpStatusCode.Found);
                        r.Headers.Location = new Uri("https://evil.example/redirect");
                        return r;
                    }
                case "400_BAD_REQUEST":
                    return JsonResp(HttpStatusCode.BadRequest, "{}");
                case "404_NOT_FOUND":
                    return JsonResp(HttpStatusCode.NotFound, "{}");
                case "405_METHOD_NOT_ALLOWED":
                    return JsonResp(HttpStatusCode.MethodNotAllowed, "{}");
                case "413_TOO_LARGE":
                    return JsonResp(HttpStatusCode.RequestEntityTooLarge, "{}");
                case "415_UNSUPPORTED_MEDIA":
                    return JsonResp(HttpStatusCode.UnsupportedMediaType, "{}");
                case "408_TIMEOUT_STATUS":
                    return JsonResp(HttpStatusCode.RequestTimeout, "{}");
                case "425_TOO_EARLY":
                    return JsonResp((HttpStatusCode)425, "{}");
                case "429_RETRY_AFTER":
                    {
                        var r = JsonResp(HttpStatusCode.TooManyRequests, "{\"code\":\"submission.gateway_http_429\"}");
                        r.Headers.TryAddWithoutValidation("Retry-After", "30");
                        return r;
                    }
                case "500_INTERNAL":
                    return JsonResp(HttpStatusCode.InternalServerError, "{}");
                case "503_UNAVAILABLE":
                    return JsonResp(HttpStatusCode.ServiceUnavailable, "{}");
                case "TIMEOUT":
                    await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken);
                    return JsonResp(HttpStatusCode.OK, "{}");
                case "CONNECTION_ERROR":
                    throw new HttpRequestException("Simulated socket refusal");
                default:
                    throw new InvalidOperationException($"Unknown test classification scenario '{scenarioKey}'.");
            }
        }

        private static HttpResponseMessage JsonResp(HttpStatusCode status, string json)
            => new(status) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    private sealed class ThrowForSpecificInvoiceDecorator(
        IInvoiceSubmissionStateService inner,
        Guid targetInvoiceId) : IInvoiceSubmissionStateService
    {
        public Task<SignedInvoiceSubmissionDocumentDto?> GetSignedDocumentForSubmissionAsync(Guid invoiceId, CancellationToken cancellationToken = default)
        {
            if (invoiceId == targetInvoiceId)
            {
                throw new InvalidOperationException("Simulated failure for isolated tenant invoice.");
            }

            return inner.GetSignedDocumentForSubmissionAsync(invoiceId, cancellationToken);
        }

        public Task<string?> GetInvoiceStatusAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => inner.GetInvoiceStatusAsync(invoiceId, cancellationToken);

        public Task MarkSubmittedAsync(Guid invoiceId, DateTimeOffset submittedAt, CancellationToken cancellationToken = default)
            => inner.MarkSubmittedAsync(invoiceId, submittedAt, cancellationToken);

        public Task MarkRegisteredAsync(RegisterInvoiceReceiptCommand command, CancellationToken cancellationToken = default)
            => inner.MarkRegisteredAsync(command, cancellationToken);

        public Task MarkRejectedAsync(RejectInvoiceSubmissionCommand command, CancellationToken cancellationToken = default)
            => inner.MarkRejectedAsync(command, cancellationToken);

        public Task<InvoiceSubmissionProjectionDto?> GetSubmissionProjectionAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => inner.GetSubmissionProjectionAsync(invoiceId, cancellationToken);

        public Task<InvoiceRegistrationReceiptDto?> GetRegistrationReceiptAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => inner.GetRegistrationReceiptAsync(invoiceId, cancellationToken);
    }

    private sealed class AlwaysThrowingStateService(Action onCall) : IInvoiceSubmissionStateService
    {
        public Task<SignedInvoiceSubmissionDocumentDto?> GetSignedDocumentForSubmissionAsync(Guid invoiceId, CancellationToken cancellationToken = default)
        {
            onCall();
            throw new InvalidOperationException("Simulated persistent state service failure.");
        }

        public Task<string?> GetInvoiceStatusAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Simulated persistent state service failure.");

        public Task MarkSubmittedAsync(Guid invoiceId, DateTimeOffset submittedAt, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Simulated persistent state service failure.");

        public Task MarkRegisteredAsync(RegisterInvoiceReceiptCommand command, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Simulated persistent state service failure.");

        public Task MarkRejectedAsync(RejectInvoiceSubmissionCommand command, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Simulated persistent state service failure.");

        public Task<InvoiceSubmissionProjectionDto?> GetSubmissionProjectionAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Simulated persistent state service failure.");

        public Task<InvoiceRegistrationReceiptDto?> GetRegistrationReceiptAsync(Guid invoiceId, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Simulated persistent state service failure.");
    }

    private sealed class PauseOnceSubmissionWorkerHooks(Guid targetSubmissionId) : ISubmissionWorkerHooks
    {
        private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _triggered;

        public Task Paused => _paused.Task;

        public void Release() => _resume.TrySetResult();

        public async Task BeforeOutcomeWriteAsync(Guid submissionId, CancellationToken cancellationToken)
        {
            if (submissionId == targetSubmissionId && Interlocked.Exchange(ref _triggered, 1) == 0)
            {
                _paused.TrySetResult();
                await _resume.Task.WaitAsync(cancellationToken);
            }
        }
    }

    [Fact]
    public async Task Worker_TransientRetry_WhenAuditWriteFails_RollsBackPendingRetryUpdate()
    {
        await DeferPendingRowsAsync();
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        await using var spSetup = _fixture.BuildServiceProvider(clock);
        var tenantId = TenantId.New();
        var invoiceId = await CreateSignedInvoiceAsync(spSetup, tenantId);
        var queued = await EnqueueAsync(spSetup, tenantId, invoiceId);

        await using var spFailingAudit = _fixture.BuildServiceProvider(
            clock,
            configureOverrides: services =>
            {
                services.RemoveAll<IAuditLogWriter>();
                services.AddScoped<IAuditLogWriter>(_ => new FailOnAttemptFailedAuditWriter());
            },
            gatewayHandlerFactory: () => new ClassificationScenarioHandler("503_UNAVAILABLE"));

        var worker = spFailingAudit.GetRequiredService<SubmissionWorker>();
        await worker.ProcessSingleBatchAsync(CancellationToken.None);

        // Because Transaction rolled back when SubmissionAttemptFailed audit write threw,
        // the submission row remains InFlight with ClaimToken intact and zero SubmissionAttemptFailed audit rows.
        await using var conn = new NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT state, last_error_code FROM submission.submissions WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", queued.SubmissionId);
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal((short)SubmissionState.InFlight, r.GetInt16(0));
            Assert.True(r.IsDBNull(1));
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM audit.audit_logs WHERE tenant_id = @t AND entity_id = @id AND action = 'SubmissionAttemptFailed';";
            cmd.Parameters.AddWithValue("@t", tenantId.Value);
            cmd.Parameters.AddWithValue("@id", invoiceId.ToString());
            Assert.Equal(0L, Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        }

        await DeferPendingRowsAsync(invoiceId);
    }

    [Fact]
    public async Task Worker_TransientRetry_WhenAuditWriteFails_StaysInFlightWithUnchangedAccountingAndRecoversAfterLeaseExpiry()
    {
        await DeferPendingRowsAsync();
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        await using var spSetup = _fixture.BuildServiceProvider(clock);
        var tenantId = TenantId.New();
        var invoiceId = await CreateSignedInvoiceAsync(spSetup, tenantId);
        var queued = await EnqueueAsync(spSetup, tenantId, invoiceId);

        DateTimeOffset initialNextAttemptAt;
        await using (var initConn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await initConn.OpenAsync();
            await using var cmd = initConn.CreateCommand();
            cmd.CommandText = "SELECT next_attempt_at FROM submission.submissions WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", queued.SubmissionId);
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            initialNextAttemptAt = r.GetFieldValue<DateTimeOffset>(0);
        }

        // 1. Run worker with IAuditLogWriter failing inside the Transient-retry branch.
        await using (var spFailingAudit = _fixture.BuildServiceProvider(
            clock,
            configureOverrides: services =>
            {
                services.RemoveAll<IAuditLogWriter>();
                services.AddScoped<IAuditLogWriter>(_ => new FailOnAttemptFailedAuditWriter());
            },
            gatewayHandlerFactory: () => new ClassificationScenarioHandler("503_UNAVAILABLE")))
        {
            var failingWorker = spFailingAudit.GetRequiredService<SubmissionWorker>();
            var processed = await failingWorker.ProcessSingleBatchAsync(CancellationToken.None);
            Assert.Equal(0, processed);
        }

        // Verify rollback preserved InFlight state, attempt_count=1, original next_attempt_at, active lease/claim, zero partial audit rows, and Submitted invoice status.
        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
SELECT state, attempt_count, last_error_code, claim_token, lease_expires_at, next_attempt_at
FROM submission.submissions
WHERE id = @id;";
                cmd.Parameters.AddWithValue("@id", queued.SubmissionId);
                await using var r = await cmd.ExecuteReaderAsync();
                Assert.True(await r.ReadAsync());
                Assert.Equal((short)SubmissionState.InFlight, r.GetInt16(0));
                Assert.Equal(1, r.GetInt32(1));
                Assert.True(r.IsDBNull(2));
                Assert.False(r.IsDBNull(3));
                Assert.False(r.IsDBNull(4));
                var leaseExpiresAt = r.GetFieldValue<DateTimeOffset>(4);
                Assert.True(leaseExpiresAt > clock.GetUtcNow());
                Assert.Equal(initialNextAttemptAt, r.GetFieldValue<DateTimeOffset>(5));
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT status FROM invoicing.invoices WHERE id = @id;";
                cmd.Parameters.AddWithValue("@id", invoiceId);
                Assert.Equal((short)4, Convert.ToInt16(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
SELECT
    COUNT(*) FILTER (WHERE action = 'InvoiceSubmissionQueued'),
    COUNT(*) FILTER (WHERE action = 'SubmissionAttemptFailed')
FROM audit.audit_logs
WHERE tenant_id = @t AND entity_id = @id;";
                cmd.Parameters.AddWithValue("@t", tenantId.Value);
                cmd.Parameters.AddWithValue("@id", invoiceId.ToString());
                await using var r = await cmd.ExecuteReaderAsync();
                Assert.True(await r.ReadAsync());
                Assert.Equal(1L, r.GetInt64(0));
                Assert.Equal(0L, r.GetInt64(1));
            }
        }

        // 2. Advance clock past the 2-minute LeaseDuration; healthy worker reclaims the expired InFlight row and completes registration.
        clock.AdvanceBy(TimeSpan.FromMinutes(3));
        await using var spHealthy = _fixture.BuildServiceProvider(clock);
        var healthyWorker = spHealthy.GetRequiredService<SubmissionWorker>();
        var recovered = await healthyWorker.ProcessSingleBatchAsync(CancellationToken.None);
        Assert.Equal(1, recovered);

        var finalStatus = await GetStatusAsync(spHealthy, tenantId, invoiceId);
        Assert.NotNull(finalStatus);
        Assert.Equal("Succeeded", finalStatus!.State);
        Assert.Equal(2, finalStatus.AttemptCount);
        Assert.Null(finalStatus.LastErrorCode);

        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT claim_token, lease_expires_at FROM submission.submissions WHERE id = @id;";
                cmd.Parameters.AddWithValue("@id", queued.SubmissionId);
                await using var r = await cmd.ExecuteReaderAsync();
                Assert.True(await r.ReadAsync());
                Assert.True(r.IsDBNull(0));
                Assert.True(r.IsDBNull(1));
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "SELECT status FROM invoicing.invoices WHERE id = @id;";
                cmd.Parameters.AddWithValue("@id", invoiceId);
                Assert.Equal((short)5, Convert.ToInt16(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
SELECT
    COUNT(*) FILTER (WHERE action = 'InvoiceRegistered'),
    COUNT(*) FILTER (WHERE action = 'SubmissionAttemptFailed')
FROM audit.audit_logs
WHERE tenant_id = @t AND entity_id = @id;";
                cmd.Parameters.AddWithValue("@t", tenantId.Value);
                cmd.Parameters.AddWithValue("@id", invoiceId.ToString());
                await using var r = await cmd.ExecuteReaderAsync();
                Assert.True(await r.ReadAsync());
                Assert.Equal(1L, r.GetInt64(0));
                Assert.Equal(0L, r.GetInt64(1));
            }
        }

        await using var auditScope = spHealthy.CreateAsyncScope();
        auditScope.ServiceProvider.GetRequiredService<BackgroundTenantContext>().SetTenant(tenantId);
        var chainVerify = await auditScope.ServiceProvider.GetRequiredService<IAuditChainVerificationService>().VerifyCurrentTenantAsync();
        Assert.True(chainVerify.IsValid, chainVerify.FailureReason);
    }

    [Fact]
    public void SubmissionDbContext_HasNoPendingModelChanges()
    {
        var options = new DbContextOptionsBuilder<SubmissionDbContext>()
            .UseNpgsql(_fixture.ConnectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "submission"))
            .Options;

        using var context = new SubmissionDbContext(options, new DevTenantContext());
        Assert.False(context.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task ResubmitAsync_AfterTransientDeadLetter_CompletesToRegistered_PreservingPriorAuditHistoryAndValidChain()
    {
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        await DeferPendingRowsAsync();

        // Phase 1: 503 outage with MaxAttempts=2 drives submission to DeadLettered
        await using var spOutage = _fixture.BuildServiceProvider(
            clock,
            gatewayHandlerFactory: () => new ClassificationScenarioHandler("503_UNAVAILABLE"),
            maxAttempts: 2,
            jitterSample: 0.0);

        var tenantId = TenantId.New();
        var actorUserId = Guid.NewGuid();
        var invoiceId = await CreateSignedInvoiceAsync(spOutage, tenantId);
        var queued = await EnqueueAsync(spOutage, tenantId, invoiceId);

        var outageWorker = spOutage.GetRequiredService<SubmissionWorker>();
        await outageWorker.ProcessSingleBatchAsync(CancellationToken.None);
        clock.AdvanceBy(TimeSpan.FromSeconds(10));
        await outageWorker.ProcessSingleBatchAsync(CancellationToken.None);

        var dead = await GetStatusAsync(spOutage, tenantId, invoiceId);
        Assert.NotNull(dead);
        Assert.Equal("DeadLettered", dead!.State);
        Assert.Equal(2, dead.AttemptCount);

        // Phase 2: Admin explicitly resubmits -> requeues back to Pending with AttemptCount=0 and ResubmitCount=1
        SubmissionResubmitResultDto resubmitted;
        await using (var resubmitScope = spOutage.CreateAsyncScope())
        {
            resubmitScope.ServiceProvider.GetRequiredService<BackgroundTenantContext>().SetTenant(tenantId);
            resubmitted = await resubmitScope.ServiceProvider.GetRequiredService<ISubmissionService>()
                .ResubmitAsync(invoiceId, actorUserId);
        }

        Assert.Equal(queued.SubmissionId, resubmitted.SubmissionId);
        Assert.Equal("Pending", resubmitted.State);
        Assert.Equal(1, resubmitted.ResubmitCount);
        Assert.Equal(actorUserId, resubmitted.ResubmittedByUserId);

        // Phase 3: Healthy gateway + worker processes the requeued submission to Succeeded / Registered
        var probe = new RecordingGatewayProbeHandler();
        await using var spHealthy = _fixture.BuildServiceProvider(
            clock,
            gatewayHandlerFactory: () => probe,
            maxAttempts: 2);

        var healthyWorker = spHealthy.GetRequiredService<SubmissionWorker>();
        var claimed = await healthyWorker.ProcessSingleBatchAsync(CancellationToken.None);
        Assert.Equal(1, claimed);

        var done = await GetStatusAsync(spHealthy, tenantId, invoiceId);
        Assert.NotNull(done);
        Assert.Equal("Succeeded", done!.State);
        Assert.Equal(1, done.AttemptCount);
        Assert.Equal(1, done.ResubmitCount);
        Assert.Equal(actorUserId, done.LastResubmittedByUserId);
        Assert.Null(done.LastErrorCode);

        // Prior audit entries (SubmissionAttemptFailed, SubmissionDeadLettered) must remain intact alongside InvoiceSubmissionResubmitted and InvoiceRegistered
        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = @"
SELECT
    COUNT(*) FILTER (WHERE action = 'SubmissionAttemptFailed'),
    COUNT(*) FILTER (WHERE action = 'SubmissionDeadLettered'),
    COUNT(*) FILTER (WHERE action = 'InvoiceSubmissionResubmitted'),
    COUNT(*) FILTER (WHERE action = 'InvoiceRegistered')
FROM audit.audit_logs
WHERE tenant_id = @t AND entity_id = @id;";
            cmd.Parameters.AddWithValue("@t", tenantId.Value);
            cmd.Parameters.AddWithValue("@id", invoiceId.ToString());
            await using var r = await cmd.ExecuteReaderAsync();
            Assert.True(await r.ReadAsync());
            Assert.Equal(2L, r.GetInt64(0));
            Assert.Equal(1L, r.GetInt64(1));
            Assert.Equal(1L, r.GetInt64(2));
            Assert.Equal(1L, r.GetInt64(3));
        }

        await using var auditScope = spHealthy.CreateAsyncScope();
        auditScope.ServiceProvider.GetRequiredService<BackgroundTenantContext>().SetTenant(tenantId);
        var verify = await auditScope.ServiceProvider.GetRequiredService<IAuditChainVerificationService>().VerifyCurrentTenantAsync();
        Assert.True(verify.IsValid, verify.FailureReason);
    }

    [Fact]
    public async Task DeadLetterAfterAcceptedResponseLost_ThenAdminResubmit_ReusesSameIdempotencyKeyAndProducesSingleRegistration()
    {
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        await DeferPendingRowsAsync();

        // Phase 1: MaxAttempts=1 + suffix 9997 -> MockTtnGateway registers invoice & returns 200 after delay,
        // client times out at 350ms (ambiguous accepted-but-response-lost) and dead-letters the submission.
        await using var spTimeout = _fixture.BuildServiceProvider(
            clock,
            attemptTimeoutMs: 350,
            maxAttempts: 1,
            jitterSample: 0.0);

        var tenantId = TenantId.New();
        var adminUserId = Guid.NewGuid();
        var invoiceId = await CreateSignedInvoiceAsync(spTimeout, tenantId, seedLastSequenceBeforeIssue: 9996);

        string docSha256;
        await using (var docScope = spTimeout.CreateAsyncScope())
        {
            docScope.ServiceProvider.GetRequiredService<BackgroundTenantContext>().SetTenant(tenantId);
            var doc = await docScope.ServiceProvider.GetRequiredService<IInvoiceSubmissionStateService>()
                .GetSignedDocumentForSubmissionAsync(invoiceId);
            Assert.NotNull(doc);
            docSha256 = Convert.ToHexStringLower(SHA256.HashData(doc!.SignedDocumentBytes));
        }

        var queued = await EnqueueAsync(spTimeout, tenantId, invoiceId);
        var workerTimeout = spTimeout.GetRequiredService<SubmissionWorker>();
        await workerTimeout.ProcessSingleBatchAsync(CancellationToken.None);

        var dead = await GetStatusAsync(spTimeout, tenantId, invoiceId);
        Assert.NotNull(dead);
        Assert.Equal("DeadLettered", dead!.State);
        Assert.Equal(1, dead.AttemptCount);
        Assert.Equal("submission.gateway_timeout", dead.LastErrorCode);

        // MockTtnGateway MUST already hold exactly 1 issued registration for this signed document SHA-256
        var store = _fixture.GatewayFactory.Services.GetRequiredService<MockTtnInMemoryStore>();
        var issuedAfterTimeout = store.GetIssuedRegistrationsForDocument(docSha256);
        var firstRegRef = Assert.Single(issuedAfterTimeout);
        Assert.Equal(0, store.GetReplayCount(queued.SubmissionId.ToString("D")));

        // Phase 2: Admin calls ResubmitAsync -> preserves SubmissionId as Idempotency-Key
        await using (var resubmitScope = spTimeout.CreateAsyncScope())
        {
            resubmitScope.ServiceProvider.GetRequiredService<BackgroundTenantContext>().SetTenant(tenantId);
            var resubmitted = await resubmitScope.ServiceProvider.GetRequiredService<ISubmissionService>()
                .ResubmitAsync(invoiceId, adminUserId);
            Assert.Equal(queued.SubmissionId, resubmitted.SubmissionId);
            Assert.Equal("Pending", resubmitted.State);
            Assert.Equal(1, resubmitted.ResubmitCount);
        }

        // Phase 3: Worker picks up the resubmitted row with full timeout and SAME SubmissionId
        clock.AdvanceBy(TimeSpan.FromSeconds(5));
        var probeHandler = new RecordingGatewayProbeHandler();
        await using var spRecover = _fixture.BuildServiceProvider(
            clock,
            gatewayHandlerFactory: () => probeHandler,
            attemptTimeoutMs: 10_000,
            maxAttempts: 1);

        var workerRecover = spRecover.GetRequiredService<SubmissionWorker>();
        await workerRecover.ProcessSingleBatchAsync(CancellationToken.None);

        var recovered = await GetStatusAsync(spRecover, tenantId, invoiceId);
        Assert.NotNull(recovered);
        Assert.Equal(queued.SubmissionId, recovered!.SubmissionId);
        Assert.Equal("Succeeded", recovered.State);
        Assert.Equal(1, recovered.ResubmitCount);

        // Key safety proof: identical Idempotency-Key sent -> Mock gateway replayed stored outcome -> ZERO duplicate registration!
        Assert.Equal([queued.SubmissionId.ToString("D")], probeHandler.SentIdempotencyKeys.ToArray());
        Assert.Equal(1, probeHandler.ReplayedCount);
        var issuedAfterResubmit = store.GetIssuedRegistrationsForDocument(docSha256);
        var finalGatewayRegRef = Assert.Single(issuedAfterResubmit);
        Assert.Equal(firstRegRef, finalGatewayRegRef);
        Assert.True(store.GetReplayCount(queued.SubmissionId.ToString("D")) >= 1);

        await using (var projScope = spRecover.CreateAsyncScope())
        {
            projScope.ServiceProvider.GetRequiredService<BackgroundTenantContext>().SetTenant(tenantId);
            var proj = await projScope.ServiceProvider.GetRequiredService<IInvoiceSubmissionStateService>()
                .GetSubmissionProjectionAsync(invoiceId);
            Assert.NotNull(proj);
            Assert.Equal(firstRegRef, proj!.RegistrationReference);

            var chainVerify = await projScope.ServiceProvider.GetRequiredService<IAuditChainVerificationService>()
                .VerifyCurrentTenantAsync();
            Assert.True(chainVerify.IsValid, chainVerify.FailureReason);
        }
    }

    [Fact]
    public async Task ResubmitAsync_WaitsOnForUpdateRowLock_AndCompletesAfterBlockerRollsBack()
    {
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        await DeferPendingRowsAsync();
        await using var sp = _fixture.BuildServiceProvider(
            clock,
            gatewayHandlerFactory: () => new ClassificationScenarioHandler("503_UNAVAILABLE"),
            maxAttempts: 1,
            jitterSample: 0.0);

        var tenantId = TenantId.New();
        var adminUserId = Guid.NewGuid();
        var invoiceId = await CreateSignedInvoiceAsync(sp, tenantId);
        var queued = await EnqueueAsync(sp, tenantId, invoiceId);
        await sp.GetRequiredService<SubmissionWorker>().ProcessSingleBatchAsync(CancellationToken.None);

        var dead = await GetStatusAsync(sp, tenantId, invoiceId);
        Assert.Equal("DeadLettered", dead!.State);

        await using var blockerConn = new NpgsqlConnection(_fixture.ConnectionString);
        await blockerConn.OpenAsync();
        await using var blockerTx = await blockerConn.BeginTransactionAsync();
        await using (var lockCmd = blockerConn.CreateCommand())
        {
            lockCmd.Transaction = blockerTx;
            lockCmd.CommandText = "SELECT id FROM submission.submissions WHERE tenant_id = @t AND invoice_id = @i FOR UPDATE;";
            lockCmd.Parameters.AddWithValue("@t", tenantId.Value);
            lockCmd.Parameters.AddWithValue("@i", invoiceId);
            Assert.Equal(queued.SubmissionId, (Guid)(await lockCmd.ExecuteScalarAsync())!);
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resubmitTask = Task.Run(async () =>
        {
            await using var scope = sp.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<BackgroundTenantContext>().SetTenant(tenantId);
            var svc = scope.ServiceProvider.GetRequiredService<ISubmissionService>();
            started.TrySetResult();
            return await svc.ResubmitAsync(invoiceId, adminUserId, cts.Token);
        }, cts.Token);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var finishedWhileLocked = await Task.WhenAny(resubmitTask, Task.Delay(750)) == resubmitTask;
        Assert.False(finishedWhileLocked, "ResubmitAsync must block on SELECT ... FOR UPDATE until blocker transaction ends.");

        await blockerTx.RollbackAsync();

        var result = await resubmitTask.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(queued.SubmissionId, result.SubmissionId);
        Assert.Equal("Pending", result.State);
        Assert.Equal(1, result.ResubmitCount);
    }

    [Fact]
    public async Task ResubmitAsync_WaitsOnForUpdateRowLock_AndThrowsNotResubmittableAfterBlockerCommitsPending()
    {
        var clock = new MutableTestTimeProvider(DateTimeOffset.UtcNow);
        await DeferPendingRowsAsync();
        await using var sp = _fixture.BuildServiceProvider(
            clock,
            gatewayHandlerFactory: () => new ClassificationScenarioHandler("503_UNAVAILABLE"),
            maxAttempts: 1,
            jitterSample: 0.0);

        var tenantId = TenantId.New();
        var adminUserId = Guid.NewGuid();
        var invoiceId = await CreateSignedInvoiceAsync(sp, tenantId);
        var queued = await EnqueueAsync(sp, tenantId, invoiceId);
        await sp.GetRequiredService<SubmissionWorker>().ProcessSingleBatchAsync(CancellationToken.None);

        var dead = await GetStatusAsync(sp, tenantId, invoiceId);
        Assert.Equal("DeadLettered", dead!.State);

        await using var blockerConn = new NpgsqlConnection(_fixture.ConnectionString);
        await blockerConn.OpenAsync();
        await using var blockerTx = await blockerConn.BeginTransactionAsync();
        await using (var lockCmd = blockerConn.CreateCommand())
        {
            lockCmd.Transaction = blockerTx;
            lockCmd.CommandText = "SELECT id FROM submission.submissions WHERE tenant_id = @t AND invoice_id = @i FOR UPDATE;";
            lockCmd.Parameters.AddWithValue("@t", tenantId.Value);
            lockCmd.Parameters.AddWithValue("@i", invoiceId);
            Assert.Equal(queued.SubmissionId, (Guid)(await lockCmd.ExecuteScalarAsync())!);
        }

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resubmitTask = Task.Run(async () =>
        {
            await using var scope = sp.CreateAsyncScope();
            scope.ServiceProvider.GetRequiredService<BackgroundTenantContext>().SetTenant(tenantId);
            var svc = scope.ServiceProvider.GetRequiredService<ISubmissionService>();
            started.TrySetResult();
            return await svc.ResubmitAsync(invoiceId, adminUserId, cts.Token);
        }, cts.Token);

        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var finishedWhileLocked = await Task.WhenAny(resubmitTask, Task.Delay(750)) == resubmitTask;
        Assert.False(finishedWhileLocked, "ResubmitAsync must block on SELECT ... FOR UPDATE until blocker transaction ends.");

        await using (var updateCmd = blockerConn.CreateCommand())
        {
            updateCmd.Transaction = blockerTx;
            updateCmd.CommandText = "UPDATE submission.submissions SET state = 1, attempt_count = 0, updated_at = NOW() WHERE tenant_id = @t AND invoice_id = @i;";
            updateCmd.Parameters.AddWithValue("@t", tenantId.Value);
            updateCmd.Parameters.AddWithValue("@i", invoiceId);
            Assert.Equal(1, await updateCmd.ExecuteNonQueryAsync());
        }

        await blockerTx.CommitAsync();

        var ex = await Assert.ThrowsAsync<SubmissionNotResubmittableException>(
            () => resubmitTask.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("submission.not_resubmittable", ex.Code);
        Assert.Equal("Pending", ex.CurrentState);
    }

    private sealed class FailOnAttemptFailedAuditWriter : IAuditLogWriter
    {
        public Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            if (string.Equals(entry.Action, "SubmissionAttemptFailed", StringComparison.Ordinal))
            {
                throw new InvalidOperationException("Simulated SubmissionAttemptFailed audit failure.");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class RecordingLoggerProvider : ILoggerProvider
    {
        public ConcurrentQueue<string> Messages { get; } = new();

        public ILogger CreateLogger(string categoryName) => new RecordingLogger(Messages);

        public void Dispose()
        {
        }

        private sealed class RecordingLogger(ConcurrentQueue<string> messages) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;

            public void Log<TState>(
                LogLevel logLevel,
                EventId eventId,
                TState state,
                Exception? exception,
                Func<TState, Exception?, string> formatter)
                => messages.Enqueue(formatter(state, exception));
        }
    }
}
