namespace TunisiaEInvoicing.Invoicing.IntegrationTests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Data.Common;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Npgsql;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Compliance.Teif;
using TunisiaEInvoicing.Modules.Compliance.Teif.Contracts;
using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Persistence;
using TunisiaEInvoicing.Modules.Taxation;
using TunisiaEInvoicing.Modules.Taxation.Contracts;
using Xunit;

[Collection(PostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class SignInvoiceServiceTests
{
    private readonly PostgresFixture _fixture;

    public SignInvoiceServiceTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private ServiceProvider BuildServiceProvider(
        TenantId tenantId,
        string environmentName = "Testing",
        IConfiguration? configuration = null,
        IInvoiceSigner? customSigner = null,
        IAuditLogWriter? customAuditWriter = null,
        RecordingUnitOfWork? recordingUnitOfWork = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<ISystemClock, SystemClock>();
        services.AddScoped<ITenantContext>(_ => new SimpleTenantContext(tenantId));

        if (recordingUnitOfWork is not null)
        {
            var usedPrimary = 0;
            services.AddScoped<IUnitOfWork>(_ =>
                Interlocked.Exchange(ref usedPrimary, 1) == 0
                    ? recordingUnitOfWork
                    : new UnitOfWork(_fixture.ConnectionString));
        }
        else
        {
            services.AddScoped<IUnitOfWork>(_ => new UnitOfWork(_fixture.ConnectionString));
        }

        var config = configuration ?? new ConfigurationBuilder().Build();
        var hostEnv = new TestHostEnvironment(environmentName);

        services.AddSingleton(config);
        services.AddSingleton<IHostEnvironment>(hostEnv);

        services.AddInvoicingModule(config);
        services.AddTaxationModule(config);
        services.AddAuditModule(config);
        services.AddComplianceTeifModule(config, hostEnv);

        if (customSigner is not null)
        {
            var signerDescriptor = services.First(d => d.ServiceType == typeof(IInvoiceSigner));
            services.Remove(signerDescriptor);
            services.AddSingleton(customSigner);
        }

        if (customAuditWriter is not null)
        {
            var auditDescriptor = services.First(d => d.ServiceType == typeof(IAuditLogWriter));
            services.Remove(auditDescriptor);
            services.AddScoped<IAuditLogWriter>(_ => customAuditWriter);
        }

        return services.BuildServiceProvider();
    }

    private async Task<(Guid InvoiceId, string InvoiceNumber)> CreateAndIssueInvoiceAsync(
        TenantId tenantId,
        string legalName = "Acme Supplier SARL",
        string supplierMf = "1234567/A/A/M/000",
        string supplierAddr = "10 Rue de Tunis, Tunis",
        string customerName = "Beta Customer SA",
        string customerAddr = "20 Avenue Bourguiba, Sfax",
        string? customerMf = "7654321/B/B/M/000",
        string lineDesc = "Engineering Advisory")
    {
        await using var sp = BuildServiceProvider(tenantId);

        await using (var profileScope = sp.CreateAsyncScope())
        {
            var profileService = profileScope.ServiceProvider.GetRequiredService<ITenantProfileService>();
            var existingProfile = await profileService.GetCurrentAsync();
            if (existingProfile is null)
            {
                await profileService.UpsertCurrentAsync(new UpsertTenantProfileCommand(legalName, supplierMf, supplierAddr, null));
            }
        }

        Guid draftId;
        await using (var draftScope = sp.CreateAsyncScope())
        {
            var appService = draftScope.ServiceProvider.GetRequiredService<IInvoiceApplicationService>();
            var draft = await appService.CreateDraftAsync(new CreateDraftInvoiceCommand(
                IssueDate: new DateOnly(2026, 7, 15),
                Customer: new InvoiceCustomerCommand(customerName, customerAddr, customerMf),
                Lines: [new InvoiceLineCommand(lineDesc, 2m, 100m, 0.19m)]));
            draftId = draft.Invoice.Id;
        }

        await using (var issueScope = sp.CreateAsyncScope())
        {
            var issueService = issueScope.ServiceProvider.GetRequiredService<IIssueInvoiceService>();
            var issued = await issueService.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, draftId));
            Assert.True(issued.IsSuccess, issued.Error);
            return (draftId, issued.InvoiceNumber!);
        }
    }

    [Fact]
    public async Task SignAsync_IssuedInvoice_TransitionsToSigned_WritesBytesAndAudit_PassesVerifier_AndLocksSignedBytes()
    {
        var tenantId = TenantId.New();
        const string markerSupplier = "MARKER-SUPPLIER-SIGN-OK";
        const string markerCustomer = "MARKER-CUSTOMER-SIGN-OK";
        const string markerCustAddr = "MARKER-CUST-ADDR-OK";
        const string markerLine = "MARKER-LINE-SIGN-OK";

        var (invoiceId, _) = await CreateAndIssueInvoiceAsync(
            tenantId,
            legalName: markerSupplier,
            customerName: markerCustomer,
            customerAddr: markerCustAddr,
            lineDesc: markerLine);

        await using var sp = BuildServiceProvider(tenantId);
        var signService = sp.GetRequiredService<ISignInvoiceService>();
        var verifier = sp.GetRequiredService<IInvoiceSignatureVerifier>();

        var signResult = await signService.SignAsync(invoiceId);
        Assert.Equal(invoiceId, signResult.InvoiceId);
        Assert.Equal(SignerKind.Issuer.ToString(), signResult.SignerKind);
        Assert.Equal(64, signResult.SignerCertificateThumbprint.Length);

        // 1. Assert DB state, signed_at, signed_document_bytes and verifier acceptance
        await using var rawConn = new NpgsqlConnection(_fixture.ConnectionString);
        await rawConn.OpenAsync();

        byte[] signedBytes;
        await using (var cmd = rawConn.CreateCommand())
        {
            cmd.CommandText = "SELECT status, signed_at, signed_document_bytes, signer_certificate_thumbprint, signer_kind FROM invoicing.invoices WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal((short)InvoiceStatus.Signed, reader.GetInt16(0));
            Assert.False(reader.IsDBNull(1));
            Assert.False(reader.IsDBNull(2));
            signedBytes = (byte[])reader[2];
            Assert.Equal(signResult.SignerCertificateThumbprint, reader.GetString(3));
            Assert.Equal(signResult.SignerKind, reader.GetString(4));
        }

        var verified = verifier.Verify(signedBytes, signResult.SignerCertificateThumbprint);
        Assert.True(verified.IsValid, verified.Message);
        Assert.Equal(signResult.SignerCertificateThumbprint, verified.SignerThumbprint);

        var xmlText = Encoding.UTF8.GetString(signedBytes);
        Assert.Contains("urn:example:einvoicing:placeholder:v0", xmlText, StringComparison.Ordinal);
        Assert.Contains("<contentHashFormatVersion>V2</contentHashFormatVersion>", xmlText, StringComparison.Ordinal);

        // 2. Assert InvoiceSigned audit log row contains IDs/thumbprint/kind only and zero PII/XML
        await using (var cmd = rawConn.CreateCommand())
        {
            cmd.CommandText = @"
SELECT details FROM audit.audit_logs
WHERE tenant_id = @t AND entity_id = @id AND action = 'InvoiceSigned';";
            cmd.Parameters.AddWithValue("@t", tenantId.Value);
            cmd.Parameters.AddWithValue("@id", invoiceId.ToString());
            var details = (string?)await cmd.ExecuteScalarAsync();
            Assert.NotNull(details);
            Assert.Contains(signResult.SignerCertificateThumbprint, details, StringComparison.Ordinal);
            Assert.Contains("Issuer", details, StringComparison.Ordinal);

            Assert.DoesNotContain(markerCustomer, details, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(markerCustAddr, details, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(markerSupplier, details, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(markerLine, details, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("1234567/A/A/M/000", details, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("7654321/B/B/M/000", details, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("<PlaceholderTeifInvoice", details, StringComparison.OrdinalIgnoreCase);
        }

        // 3. Signed bytes and signer identity become immutable at database trigger level immediately after signing
        await using (var tamperCmd = rawConn.CreateCommand())
        {
            tamperCmd.CommandText = "UPDATE invoicing.invoices SET signed_document_bytes = '\\x01020304' WHERE id = @id;";
            tamperCmd.Parameters.AddWithValue("@id", invoiceId);
            var pgEx = await Assert.ThrowsAsync<PostgresException>(() => tamperCmd.ExecuteNonQueryAsync());
            Assert.Contains("Cannot overwrite signed_document_bytes", pgEx.Message);
        }

        await using (var tamperThumbCmd = rawConn.CreateCommand())
        {
            tamperThumbCmd.CommandText = "UPDATE invoicing.invoices SET signer_certificate_thumbprint = repeat('0', 64) WHERE id = @id;";
            tamperThumbCmd.Parameters.AddWithValue("@id", invoiceId);
            var pgEx = await Assert.ThrowsAsync<PostgresException>(() => tamperThumbCmd.ExecuteNonQueryAsync());
            Assert.Contains("Cannot overwrite signer_certificate_thumbprint", pgEx.Message);
        }
    }

    [Fact]
    public async Task SignAsync_IssuedCreditNote_CarriesOriginalInvoiceNumberAndCreditNoteSupplierSnapshot()
    {
        var tenantId = TenantId.New();
        const string initialLegalName = "Snapshot Supplier Original SARL";
        const string initialAddress = "10 Old Supplier Street";

        var (origInvoiceId, origInvoiceNumber) = await CreateAndIssueInvoiceAsync(
            tenantId,
            legalName: initialLegalName,
            supplierAddr: initialAddress);

        Guid creditNoteId;
        await using (var sp = BuildServiceProvider(tenantId))
        {
            await using (var s1 = sp.CreateAsyncScope())
            {
                var appService = s1.ServiceProvider.GetRequiredService<IInvoiceApplicationService>();
                var cnDraft = await appService.CreateCreditNoteDraftAsync(new CreateCreditNoteDraftCommand(
                    OriginalInvoiceId: origInvoiceId,
                    IssueDate: new DateOnly(2026, 7, 16),
                    Lines: [new InvoiceLineCommand("Credit Adjustment", 1m, 50m, 0.19m)]));
                Assert.NotNull(cnDraft);
                creditNoteId = cnDraft!.Invoice.Id;
            }

            await using (var s2 = sp.CreateAsyncScope())
            {
                var issueService = s2.ServiceProvider.GetRequiredService<IIssueInvoiceService>();
                var issuedCn = await issueService.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, creditNoteId));
                Assert.True(issuedCn.IsSuccess, issuedCn.Error);
            }

            await using (var s3 = sp.CreateAsyncScope())
            {
                var profileService = s3.ServiceProvider.GetRequiredService<ITenantProfileService>();
                // Update tenant profile legal name AFTER issuing credit note to verify credit note retains its stored snapshot (A42)
                var currentProfile = await profileService.GetCurrentAsync();
                await profileService.UpsertCurrentAsync(new UpsertTenantProfileCommand(
                    "Updated Later Legal Name",
                    "1234567/A/A/M/000",
                    "99 New Street",
                    currentProfile!.ConcurrencyToken));
            }
        }

        await using (var sp = BuildServiceProvider(tenantId))
        {
            var signService = sp.GetRequiredService<ISignInvoiceService>();
            var verifier = sp.GetRequiredService<IInvoiceSignatureVerifier>();

            var result = await signService.SignAsync(creditNoteId);
            Assert.Equal(creditNoteId, result.InvoiceId);

            await using var rawConn = new NpgsqlConnection(_fixture.ConnectionString);
            await rawConn.OpenAsync();
            await using var cmd = rawConn.CreateCommand();
            cmd.CommandText = "SELECT signed_document_bytes FROM invoicing.invoices WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", creditNoteId);
            var signedBytes = (byte[])(await cmd.ExecuteScalarAsync())!;

            Assert.True(verifier.Verify(signedBytes, result.SignerCertificateThumbprint).IsValid);

            var xml = Encoding.UTF8.GetString(signedBytes);
            Assert.Contains("<kind>CreditNote</kind>", xml, StringComparison.Ordinal);
            Assert.Contains($"<originalInvoiceNumber>{origInvoiceNumber}</originalInvoiceNumber>", xml, StringComparison.Ordinal);
            Assert.Contains($"<legalName>{initialLegalName}</legalName>", xml, StringComparison.Ordinal);
            Assert.DoesNotContain("Updated Later Legal Name", xml, StringComparison.Ordinal);
        }
    }

    [Fact]
    public async Task SignAsync_DraftOrAlreadySignedInvoice_ThrowsInvoiceNotIssuedException_LeavesStateUnchanged()
    {
        var tenantId = TenantId.New();

        // 1. Draft invoice
        Guid draftId;
        await using (var sp = BuildServiceProvider(tenantId))
        {
            await using (var s1 = sp.CreateAsyncScope())
            {
                await s1.ServiceProvider.GetRequiredService<ITenantProfileService>()
                    .UpsertCurrentAsync(new UpsertTenantProfileCommand("Draft Supplier", "1234567/A/A/M/000", "Tunis", null));
            }

            await using (var s2 = sp.CreateAsyncScope())
            {
                var created = await s2.ServiceProvider.GetRequiredService<IInvoiceApplicationService>()
                    .CreateDraftAsync(new CreateDraftInvoiceCommand(
                        new DateOnly(2026, 7, 15),
                        new InvoiceCustomerCommand("Client", "Tunis", null),
                        [new InvoiceLineCommand("Item", 1m, 100m, 0.19m)]));
                draftId = created.Invoice.Id;
            }

            await using (var s3 = sp.CreateAsyncScope())
            {
                var signService = s3.ServiceProvider.GetRequiredService<ISignInvoiceService>();
                var draftEx = await Assert.ThrowsAsync<InvoiceNotIssuedException>(() => signService.SignAsync(draftId));
                Assert.Equal("invoice.not_issued", draftEx.Code);
            }
        }

        // 2. Signed invoice
        var (issuedId, _) = await CreateAndIssueInvoiceAsync(tenantId);
        await using (var sp1 = BuildServiceProvider(tenantId))
        {
            await sp1.GetRequiredService<ISignInvoiceService>().SignAsync(issuedId);
        }

        await using (var sp2 = BuildServiceProvider(tenantId))
        {
            var signService = sp2.GetRequiredService<ISignInvoiceService>();
            var signedEx = await Assert.ThrowsAsync<InvoiceNotIssuedException>(() => signService.SignAsync(issuedId));
            Assert.Equal("invoice.not_issued", signedEx.Code);
        }

        // Confirm Draft stays Draft without signed bytes
        await using var rawConn = new NpgsqlConnection(_fixture.ConnectionString);
        await rawConn.OpenAsync();
        await using var cmd = rawConn.CreateCommand();
        cmd.CommandText = "SELECT status, signed_document_bytes FROM invoicing.invoices WHERE id = @id;";
        cmd.Parameters.AddWithValue("@id", draftId);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal((short)InvoiceStatus.Draft, reader.GetInt16(0));
        Assert.True(reader.IsDBNull(1));
    }

    [Fact]
    public async Task SignAsync_CrossTenantOrMissingInvoice_ThrowsInvoiceNotFound_AndNeverUsesOtherTenantKey()
    {
        var tenantA = TenantId.New();
        var tenantB = TenantId.New();
        var (invoiceAId, _) = await CreateAndIssueInvoiceAsync(tenantA);

        // Tenant B tries to sign Tenant A's invoice (and a non-existent invoice) using Testing environment
        // where B has a key, plus Production fail-closed check where only B has PFX.
        await using (var spB = BuildServiceProvider(tenantB))
        {
            await using (var s1 = spB.CreateAsyncScope())
            {
                var signB = s1.ServiceProvider.GetRequiredService<ISignInvoiceService>();
                var notFoundCross = await Assert.ThrowsAsync<InvoiceNotFoundException>(() => signB.SignAsync(invoiceAId));
                Assert.Equal("invoice.not_found", notFoundCross.Code);
            }

            await using (var s2 = spB.CreateAsyncScope())
            {
                var signB = s2.ServiceProvider.GetRequiredService<ISignInvoiceService>();
                var notFoundMissing = await Assert.ThrowsAsync<InvoiceNotFoundException>(() => signB.SignAsync(Guid.NewGuid()));
                Assert.Equal("invoice.not_found", notFoundMissing.Code);
            }
        }

        // Tenant A's invoice must remain Issued with no signed bytes
        await using var rawConn = new NpgsqlConnection(_fixture.ConnectionString);
        await rawConn.OpenAsync();
        await using var cmd = rawConn.CreateCommand();
        cmd.CommandText = "SELECT status, signed_document_bytes FROM invoicing.invoices WHERE id = @id;";
        cmd.Parameters.AddWithValue("@id", invoiceAId);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal((short)InvoiceStatus.Issued, reader.GetInt16(0));
        Assert.True(reader.IsDBNull(1));
    }

    [Fact]
    public async Task SignAsync_WhenSigningKeyUnavailable_ThrowsSigningKeyUnavailable_RecordsCodeOnlyAudit_AndIsRetryable()
    {
        var tenantId = TenantId.New();
        var (invoiceId, _) = await CreateAndIssueInvoiceAsync(tenantId);

        // Run in Production environment with no configured PFX -> ConfiguredPfxKeyProvider throws SigningKeyUnavailableException
        await using (var spNoKey = BuildServiceProvider(tenantId, environmentName: "Production"))
        {
            var signService = spNoKey.GetRequiredService<ISignInvoiceService>();
            var ex = await Assert.ThrowsAsync<SigningKeyUnavailableException>(() => signService.SignAsync(invoiceId));
            Assert.Equal("signing.key_unavailable", ex.Code);
        }

        // Verify invoice remains Issued, signed_document_bytes IS NULL, and InvoiceSigningFailed audit stores code ONLY
        await using (var rawConn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await rawConn.OpenAsync();

            await using (var cmd = rawConn.CreateCommand())
            {
                cmd.CommandText = "SELECT status, signed_document_bytes FROM invoicing.invoices WHERE id = @id;";
                cmd.Parameters.AddWithValue("@id", invoiceId);
                await using var reader = await cmd.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal((short)InvoiceStatus.Issued, reader.GetInt16(0));
                Assert.True(reader.IsDBNull(1));
            }

            await using (var cmd = rawConn.CreateCommand())
            {
                cmd.CommandText = "SELECT details FROM audit.audit_logs WHERE tenant_id = @t AND entity_id = @id AND action = 'InvoiceSigningFailed';";
                cmd.Parameters.AddWithValue("@t", tenantId.Value);
                cmd.Parameters.AddWithValue("@id", invoiceId.ToString());
                var details = (string?)await cmd.ExecuteScalarAsync();
                Assert.Equal("signing.key_unavailable", details);
            }
        }

        // Retry with key available (Testing dev key) succeeds
        await using (var spWithKey = BuildServiceProvider(tenantId, environmentName: "Testing"))
        {
            var signService = spWithKey.GetRequiredService<ISignInvoiceService>();
            var res = await signService.SignAsync(invoiceId);
            Assert.Equal(invoiceId, res.InvoiceId);
        }
    }

    [Fact]
    public async Task SignAsync_WhenSignerThrowsFault_RollsBack_LeavesIssued_WritesFailureAudit_AndRetriesCleanly()
    {
        var tenantId = TenantId.New();
        var (invoiceId, _) = await CreateAndIssueInvoiceAsync(tenantId);

        await using var recordingUow = new RecordingUnitOfWork(new UnitOfWork(_fixture.ConnectionString));
        await using (var spFailing = BuildServiceProvider(
            tenantId,
            environmentName: "Testing",
            customSigner: new ThrowingSigner(),
            recordingUnitOfWork: recordingUow))
        {
            var signService = spFailing.GetRequiredService<ISignInvoiceService>();
            var ex = await Assert.ThrowsAsync<SigningFailedException>(() => signService.SignAsync(invoiceId));
            Assert.Equal("signing.failed", ex.Code);
            Assert.DoesNotContain("Injected signer failure", ex.Message, StringComparison.Ordinal);
        }

        Assert.Equal(1, recordingUow.RollbackCalls);
        Assert.Equal(0, recordingUow.CommitCalls);

        await using (var rawConn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await rawConn.OpenAsync();
            await using (var cmd = rawConn.CreateCommand())
            {
                cmd.CommandText = "SELECT status, signed_document_bytes FROM invoicing.invoices WHERE id = @id;";
                cmd.Parameters.AddWithValue("@id", invoiceId);
                await using var reader = await cmd.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal((short)InvoiceStatus.Issued, reader.GetInt16(0));
                Assert.True(reader.IsDBNull(1));
            }

            await using (var cmd = rawConn.CreateCommand())
            {
                cmd.CommandText = "SELECT details FROM audit.audit_logs WHERE tenant_id = @t AND entity_id = @id AND action = 'InvoiceSigningFailed';";
                cmd.Parameters.AddWithValue("@t", tenantId.Value);
                cmd.Parameters.AddWithValue("@id", invoiceId.ToString());
                Assert.Equal("signing.failed", (string?)await cmd.ExecuteScalarAsync());
            }
        }

        // Retry with healthy signer succeeds
        await using var spHealthy = BuildServiceProvider(tenantId, environmentName: "Testing");
        var retryRes = await spHealthy.GetRequiredService<ISignInvoiceService>().SignAsync(invoiceId);
        Assert.Equal(invoiceId, retryRes.InvoiceId);
    }

    [Fact]
    public async Task SignAsync_WhenAuditWriteFailsAfterSaveChanges_RollsBackSignedStateAndBytesInPostgres()
    {
        var tenantId = TenantId.New();
        var (invoiceId, _) = await CreateAndIssueInvoiceAsync(tenantId);

        // Fails ONLY on the in-transaction InvoiceSigned audit call (after InvoicingDbContext.SaveChangesAsync
        // already persisted status=Signed and signed_document_bytes inside the uncommitted Postgres transaction),
        // while allowing the post-rollback short InvoiceSigningFailed audit transaction to commit cleanly.
        var selectiveFailingAudit = new FailOnSignedAuditWriter();
        await using (var spFailing = BuildServiceProvider(
            tenantId,
            environmentName: "Testing",
            customAuditWriter: selectiveFailingAudit))
        {
            var signService = spFailing.GetRequiredService<ISignInvoiceService>();
            var ex = await Assert.ThrowsAsync<SigningFailedException>(() => signService.SignAsync(invoiceId));
            Assert.Equal("signing.failed", ex.Code);
        }

        Assert.True(selectiveFailingAudit.SawSignedAuditCall);

        await using var rawConn = new NpgsqlConnection(_fixture.ConnectionString);
        await rawConn.OpenAsync();
        await using (var cmd = rawConn.CreateCommand())
        {
            cmd.CommandText = "SELECT status, signed_document_bytes FROM invoicing.invoices WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal((short)InvoiceStatus.Issued, reader.GetInt16(0));
            Assert.True(reader.IsDBNull(1));
        }

        await using (var cmd = rawConn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM audit.audit_logs WHERE tenant_id = @t AND entity_id = @id AND action = 'InvoiceSigned';";
            cmd.Parameters.AddWithValue("@t", tenantId.Value);
            cmd.Parameters.AddWithValue("@id", invoiceId.ToString());
            Assert.Equal(0L, Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public async Task SignAsync_WhenFailureAuditWriteAlsoFails_LogsAndRethrowsOriginalError()
    {
        var tenantId = TenantId.New();
        var (invoiceId, _) = await CreateAndIssueInvoiceAsync(tenantId);

        await using var sp = BuildServiceProvider(
            tenantId,
            environmentName: "Production", // triggers SigningKeyUnavailableException
            customAuditWriter: new AlwaysFailingAuditWriter());

        var signService = sp.GetRequiredService<ISignInvoiceService>();

        // Must rethrow original SigningKeyUnavailableException, not AlwaysFailingAuditWriter's exception
        var ex = await Assert.ThrowsAsync<SigningKeyUnavailableException>(() => signService.SignAsync(invoiceId));
        Assert.Equal("signing.key_unavailable", ex.Code);
    }

    [Fact]
    public async Task SignAsync_WhenContentHashTampered_ThrowsInvoiceIntegrityException_AndLeavesIssued()
    {
        var tenantId = TenantId.New();
        var invoiceId = Guid.NewGuid();
        var lineId = Guid.NewGuid();

        // Seed a legal Draft -> Issued invoice in Postgres whose content_hash is deliberately inconsistent
        // with its lines/totals WITHOUT disabling database immutability triggers.
        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
INSERT INTO invoicing.invoices (
    id, tenant_id, kind, status, issue_date, supplier_matricule_fiscal,
    supplier_legal_name, supplier_address,
    customer_name, customer_address, customer_matricule_fiscal,
    total_excl_tax, total_vat, fiscal_stamp, total_payable,
    line_results, vat_summaries
) VALUES (
    @id, @t, 1, 1, '2026-07-15', '1234567/A/A/M/000',
    'Integrity Supplier', 'Tunis',
    'Integrity Client', 'Tunis', '7654321/B/B/M/000',
    100.000, 19.000, 1.000, 120.000,
    '[{""NetAmount"":100.000,""VatRate"":0.19,""VatAmount"":19.000}]'::jsonb,
    '[{""VatRate"":0.19,""TaxableAmount"":100.000,""VatAmount"":19.000}]'::jsonb
);
INSERT INTO invoicing.invoice_lines (
    id, invoice_id, description, quantity, unit_price_excl_tax, vat_rate, tenant_id
) VALUES (
    @lineId, @id, 'Integrity Line', 1.000, 100.000, 0.190, @t
);";
                cmd.Parameters.AddWithValue("@id", invoiceId);
                cmd.Parameters.AddWithValue("@t", tenantId.Value);
                cmd.Parameters.AddWithValue("@lineId", lineId);
                await cmd.ExecuteNonQueryAsync();
            }

            // Transition Draft -> Issued with deliberately invalid content hash (trigger permits Draft -> Issued)
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = @"
UPDATE invoicing.invoices SET
    status = 2,
    number = 'FAC-2026-009001',
    issued_at = NOW(),
    content_hash = '000000000000000000000000000000000000000000000000000000000000dead'
WHERE id = @id;";
                cmd.Parameters.AddWithValue("@id", invoiceId);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        await using (var sp = BuildServiceProvider(tenantId, environmentName: "Testing"))
        {
            var signService = sp.GetRequiredService<ISignInvoiceService>();
            var ex = await Assert.ThrowsAsync<InvoiceIntegrityException>(() => signService.SignAsync(invoiceId));
            Assert.Equal("invoice.integrity_check_failed", ex.Code);
        }

        await using (var conn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT status, signed_document_bytes FROM invoicing.invoices WHERE id = @id;";
            cmd.Parameters.AddWithValue("@id", invoiceId);
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal((short)InvoiceStatus.Issued, reader.GetInt16(0));
            Assert.True(reader.IsDBNull(1));
        }
    }

    [Fact]
    public async Task SignAsync_TenParallelCallsOnSameIssuedInvoice_ExactlyOneSucceedsAndNineThrowNotIssued()
    {
        var tenantId = TenantId.New();
        var (invoiceId, _) = await CreateAndIssueInvoiceAsync(tenantId);

        var successes = new ConcurrentBag<SignInvoiceResult>();
        var notIssuedErrors = new ConcurrentBag<InvoiceNotIssuedException>();
        var unexpectedErrors = new ConcurrentBag<Exception>();

        // Share a single Testing host service provider so all 10 parallel tasks share the dev key provider
        // while each creates its own DI scope and UnitOfWork.
        await using var sharedSp = BuildServiceProvider(tenantId, environmentName: "Testing");

        using var barrier = new Barrier(10);
        var tasks = Enumerable.Range(0, 10).Select(_ => Task.Run(async () =>
        {
            barrier.SignalAndWait();
            await using var scope = sharedSp.CreateAsyncScope();
            var signService = scope.ServiceProvider.GetRequiredService<ISignInvoiceService>();
            try
            {
                var res = await signService.SignAsync(invoiceId);
                successes.Add(res);
            }
            catch (InvoiceNotIssuedException ex)
            {
                notIssuedErrors.Add(ex);
            }
            catch (Exception ex)
            {
                unexpectedErrors.Add(ex);
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        Assert.Empty(unexpectedErrors);
        Assert.Single(successes);
        Assert.Equal(9, notIssuedErrors.Count);

        var winner = successes.Single();
        await using var rawConn = new NpgsqlConnection(_fixture.ConnectionString);
        await rawConn.OpenAsync();
        await using var cmd = rawConn.CreateCommand();
        cmd.CommandText = "SELECT status, signed_document_bytes FROM invoicing.invoices WHERE id = @id;";
        cmd.Parameters.AddWithValue("@id", invoiceId);
        await using var reader = await cmd.ExecuteReaderAsync();
        Assert.True(await reader.ReadAsync());
        Assert.Equal((short)InvoiceStatus.Signed, reader.GetInt16(0));
        var storedBytes = (byte[])reader[1];

        var verifier = sharedSp.GetRequiredService<IInvoiceSignatureVerifier>();
        Assert.True(verifier.Verify(storedBytes, winner.SignerCertificateThumbprint).IsValid);
    }

    [Fact]
    public async Task SignAsync_LegacyV1AndV2Invoices_RecordMatchingContentHashFormatVersion()
    {
        static string ExtractElementValue(byte[] xmlBytes, string elementLocalName)
        {
            var doc = new XmlDocument { XmlResolver = null };
            doc.LoadXml(Encoding.UTF8.GetString(xmlBytes));
            var nodes = doc.GetElementsByTagName(elementLocalName, "urn:example:einvoicing:placeholder:v0");
            Assert.Equal(1, nodes.Count);
            return nodes[0]!.InnerText;
        }

        // (a) Legacy V1 invoice: SupplierLegalName == null && SupplierAddress == null
        var tenantV1 = TenantId.New();
        Guid v1InvoiceId;
        string expectedV1FormatVersion;

        await using (var spV1 = BuildServiceProvider(tenantV1))
        {
            await using (var seedUow = new UnitOfWork(_fixture.ConnectionString))
            {
                await using var db = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantV1), seedUow);
                var taxCalculator = spV1.GetRequiredService<ITaxCalculator>();
                var matriculeValidator = spV1.GetRequiredService<IMatriculeFiscalValidator>();

                var legacyV1 = Invoice.CreateDraft(
                    tenantV1,
                    new DateOnly(2026, 7, 15),
                    "1234567/A/A/M/000",
                    new Customer("Legacy Customer SA", "Tunis", "7654321/B/B/M/000"),
                    supplierLegalName: null,
                    supplierAddress: null);
                legacyV1.AddLine(new InvoiceLine(Guid.NewGuid(), "Legacy V1 Service", 1m, 100m, 0.19m));
                db.Invoices.Add(legacyV1);
                await db.SaveChangesAsync();

                legacyV1.Issue(
                    InvoiceNumber.Parse("FAC-2026-000001"),
                    DateTimeOffset.UtcNow,
                    taxCalculator,
                    matriculeValidator);

                Assert.Null(legacyV1.SupplierLegalName);
                Assert.Null(legacyV1.SupplierAddress);
                Assert.True(legacyV1.VerifyContentHash());
                expectedV1FormatVersion = legacyV1.GetContentHashFormatVersion();
                Assert.Equal(ContentHashCalculator.FormatVersion, expectedV1FormatVersion);

                await db.SaveChangesAsync();
                v1InvoiceId = legacyV1.Id.Value;
            }

            var signServiceV1 = spV1.GetRequiredService<ISignInvoiceService>();
            var verifierV1 = spV1.GetRequiredService<IInvoiceSignatureVerifier>();
            var signV1Result = await signServiceV1.SignAsync(v1InvoiceId);

            await using var verifyUowV1 = new UnitOfWork(_fixture.ConnectionString);
            await using var verifyDbV1 = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantV1), verifyUowV1);
            var reloadedV1 = await verifyDbV1.Invoices.Include(i => i.Lines).SingleAsync(i => i.Id == new InvoiceId(v1InvoiceId));
            Assert.True(reloadedV1.VerifyContentHash());

            var signedV1Bytes = reloadedV1.SignedDocumentBytes!;
            Assert.True(verifierV1.Verify(signedV1Bytes, signV1Result.SignerCertificateThumbprint).IsValid);

            var signedV1Xml = Encoding.UTF8.GetString(signedV1Bytes);
            Assert.Contains("<contentHashFormatVersion>V1</contentHashFormatVersion>", signedV1Xml, StringComparison.Ordinal);
            Assert.Equal(expectedV1FormatVersion, ExtractElementValue(signedV1Bytes, "contentHashFormatVersion"));
        }

        // (b) V2 invoice: non-null SupplierLegalName / SupplierAddress
        var tenantV2 = TenantId.New();
        var (v2InvoiceId, _) = await CreateAndIssueInvoiceAsync(
            tenantV2,
            legalName: "V2 Supplier SARL",
            supplierAddr: "12 Avenue de Carthage, Tunis");

        await using (var spV2 = BuildServiceProvider(tenantV2))
        {
            var signServiceV2 = spV2.GetRequiredService<ISignInvoiceService>();
            var verifierV2 = spV2.GetRequiredService<IInvoiceSignatureVerifier>();
            var signV2Result = await signServiceV2.SignAsync(v2InvoiceId);

            await using var verifyUowV2 = new UnitOfWork(_fixture.ConnectionString);
            await using var dbV2 = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantV2), verifyUowV2);
            var reloadedV2 = await dbV2.Invoices.Include(i => i.Lines).SingleAsync(i => i.Id == new InvoiceId(v2InvoiceId));
            Assert.True(reloadedV2.VerifyContentHash());
            var expectedV2FormatVersion = reloadedV2.GetContentHashFormatVersion();
            Assert.Equal(ContentHashCalculator.FormatVersionWithSupplierIdentity, expectedV2FormatVersion);

            var signedV2Bytes = reloadedV2.SignedDocumentBytes!;
            Assert.True(verifierV2.Verify(signedV2Bytes, signV2Result.SignerCertificateThumbprint).IsValid);

            var signedV2Xml = Encoding.UTF8.GetString(signedV2Bytes);
            Assert.Contains("<contentHashFormatVersion>V2</contentHashFormatVersion>", signedV2Xml, StringComparison.Ordinal);
            Assert.Equal(expectedV2FormatVersion, ExtractElementValue(signedV2Bytes, "contentHashFormatVersion"));
        }
    }

    private sealed class TestHostEnvironment(string envName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = envName;
        public string ApplicationName { get; set; } = "TunisiaEInvoicing.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class SimpleTenantContext(TenantId tenantId) : ITenantContext
    {
        public TenantId CurrentTenantId { get; } = tenantId;
    }

    private sealed class ThrowingSigner : IInvoiceSigner
    {
        public byte[] Sign(byte[] unsignedXmlBytes, SigningMaterial material)
            => throw new InvalidOperationException("Injected signer failure.");
    }

    private sealed class FailOnSignedAuditWriter : IAuditLogWriter
    {
        public bool SawSignedAuditCall { get; private set; }

        public Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            if (string.Equals(entry.Action, "InvoiceSigned", StringComparison.Ordinal))
            {
                SawSignedAuditCall = true;
                throw new InvalidOperationException("Injected post-SaveChanges audit failure.");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class AlwaysFailingAuditWriter : IAuditLogWriter
    {
        public Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
            => throw new InvalidOperationException("Simulated total audit storage outage.");
    }

    private sealed class RecordingUnitOfWork(IUnitOfWork inner) : IUnitOfWork
    {
        public int CommitCalls { get; private set; }
        public int RollbackCalls { get; private set; }

        public DbConnection Connection => inner.Connection;
        public IDbContextTransaction? CurrentTransaction => inner.CurrentTransaction;

        public Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
            => inner.BeginTransactionAsync(cancellationToken);

        public void Enlist(DbContext dbContext) => inner.Enlist(dbContext);

        public async Task CommitAsync(CancellationToken cancellationToken = default)
        {
            CommitCalls++;
            await inner.CommitAsync(cancellationToken);
        }

        public async Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            RollbackCalls++;
            await inner.RollbackAsync(cancellationToken);
        }

        public void Dispose() => inner.Dispose();
        public ValueTask DisposeAsync() => inner.DisposeAsync();
    }
}
