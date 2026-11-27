namespace TunisiaEInvoicing.Invoicing.IntegrationTests;

using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit;
using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Persistence;
using TunisiaEInvoicing.Modules.Taxation;
using Xunit;

[Collection(PostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class CreditNoteCumulativeCheckTests
{
    private readonly PostgresFixture _fixture;

    public CreditNoteCumulativeCheckTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private ServiceProvider BuildServiceProvider(TenantId tenantId)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ISystemClock, SystemClock>();
        services.AddScoped<ITenantContext>(_ => new SimpleTenantContext(tenantId));
        services.AddScoped<IUnitOfWork>(_ => new UnitOfWork(_fixture.ConnectionString));

        services.AddInvoicingModule();
        services.AddTaxationModule();
        services.AddAuditModule();

        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task ConcurrentCreditNotes_ExceedingOriginalTotal_OnlyOneSucceeds()
    {
        var tenantId = TenantId.New();
        var customer = new Customer("Original Client SARL", "Avenue Habib Bourguiba, Tunis", "7654321/B/B/M/000");
        var matriculeSupplier = "1234567/A/A/M/000";

        Guid originalId;
        Guid cn1Id;
        Guid cn2Id;

        // 1. Create and issue original invoice with total payable = 120.000 TND (100 excl + 19 VAT + 1 stamp)
        await using (var seedUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), seedUow);
            context.TenantProfiles.Add(new TenantProfile(tenantId, "Credit Supplier SARL", matriculeSupplier, "Tunis", DateTimeOffset.UtcNow));

            var orig = Invoice.CreateDraft(tenantId, new DateOnly(2026, 8, 1), matriculeSupplier, customer);
            orig.AddLine(new InvoiceLine(Guid.NewGuid(), "Original Service", 1m, 100m, 0.19m));
            context.Invoices.Add(orig);
            await context.SaveChangesAsync();
            originalId = orig.Id.Value;
        }

        await using (var spOrig = BuildServiceProvider(tenantId))
        {
            var issueService = spOrig.GetRequiredService<IIssueInvoiceService>();
            var resOrig = await issueService.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, originalId));
            Assert.True(resOrig.IsSuccess, resOrig.Error);
            Assert.Equal("FAC-2026-000001", resOrig.InvoiceNumber);
        }

        // 2. Pre-create two credit notes referencing the original invoice
        // Each credit note has line: 1 item @ 60 TND + 19% VAT (11.400) + 1 stamp = 72.400 TND total payable.
        // Both together would credit 144.800 TND > 120.000 TND original total!
        await using (var seedUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), seedUow);
            var reloadedOriginal = await context.Invoices.Include(i => i.Lines).FirstAsync(i => i.Id == new InvoiceId(originalId));

            var cn1 = Invoice.CreateCreditNote(tenantId, reloadedOriginal, new DateOnly(2026, 8, 2), matriculeSupplier, new Customer("Original Client SARL", "Avenue Habib Bourguiba, Tunis", "7654321/B/B/M/000"));
            cn1.AddLine(new InvoiceLine(Guid.NewGuid(), "Credit item 1", 1m, 60m, 0.19m));
            context.Invoices.Add(cn1);

            var cn2 = Invoice.CreateCreditNote(tenantId, reloadedOriginal, new DateOnly(2026, 8, 2), matriculeSupplier, new Customer("Original Client SARL", "Avenue Habib Bourguiba, Tunis", "7654321/B/B/M/000"));
            cn2.AddLine(new InvoiceLine(Guid.NewGuid(), "Credit item 2", 1m, 60m, 0.19m));
            context.Invoices.Add(cn2);

            await context.SaveChangesAsync();
            cn1Id = cn1.Id.Value;
            cn2Id = cn2.Id.Value;
        }

        // 3. Concurrently issue both credit notes
        var successes = new ConcurrentBag<IssueInvoiceResult>();
        var failures = new ConcurrentBag<Exception>();

        var task1 = Task.Run(async () =>
        {
            try
            {
                await using var sp = BuildServiceProvider(tenantId);
                var service = sp.GetRequiredService<IIssueInvoiceService>();
                var res = await service.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, cn1Id));
                if (res.IsSuccess) successes.Add(res);
                else failures.Add(new InvalidOperationException(res.Error));
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
        });

        var task2 = Task.Run(async () =>
        {
            try
            {
                await using var sp = BuildServiceProvider(tenantId);
                var service = sp.GetRequiredService<IIssueInvoiceService>();
                var res = await service.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, cn2Id));
                if (res.IsSuccess) successes.Add(res);
                else failures.Add(new InvalidOperationException(res.Error));
            }
            catch (Exception ex)
            {
                failures.Add(ex);
            }
        });

        await Task.WhenAll(task1, task2);

        // Exactly one must succeed and one must fail
        Assert.Single(successes);
        Assert.Single(failures);

        var success = successes.First();
        Assert.Equal("AV-2026-000001", success.InvoiceNumber);

        var failure = failures.First();
        var failureMessage = failure is CreditNoteValidationException cnEx ? cnEx.Message : failure.ToString();
        Assert.Contains("exceeds the remaining creditable balance", failureMessage);
    }

    [Fact]
    public async Task ValidateCreditNote_AgainstNonexistentNumber_ThrowsValidationException()
    {
        var tenantId = TenantId.New();
        var customer = new Customer("Client SARL", "Tunis", "7654321/B/B/M/000");

        var cnId = await InsertDraftCreditNoteRawAsync(
            tenantId,
            "1234567/A/A/M/000",
            customer,
            "FAC-2026-999999");

        await using var sp = BuildServiceProvider(tenantId);
        var issueService = sp.GetRequiredService<IIssueInvoiceService>();
        var ex = await Assert.ThrowsAsync<CreditNoteValidationException>(() =>
            issueService.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, cnId)));

        Assert.Contains("was not found", ex.Message);
    }

    [Fact]
    public async Task ValidateCreditNote_AgainstCreditNote_ThrowsValidationException()
    {
        var tenantId = TenantId.New();
        var customer = new Customer("Client SARL", "Tunis", "7654321/B/B/M/000");
        var supplier = "1234567/A/A/M/000";

        Guid origId;
        Guid cn1Id;

        // 1. Issue original invoice
        await using (var seedUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), seedUow);
            context.TenantProfiles.Add(new TenantProfile(tenantId, "Credit Note Supplier", supplier, "Tunis", DateTimeOffset.UtcNow));
            var orig = Invoice.CreateDraft(tenantId, new DateOnly(2026, 8, 1), supplier, customer);
            orig.AddLine(new InvoiceLine(Guid.NewGuid(), "Item", 1m, 100m, 0.19m));
            context.Invoices.Add(orig);
            await context.SaveChangesAsync();
            origId = orig.Id.Value;
        }

        await using (var sp = BuildServiceProvider(tenantId))
        {
            var service = sp.GetRequiredService<IIssueInvoiceService>();
            var res = await service.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, origId));
            Assert.True(res.IsSuccess);
            Assert.Equal("FAC-2026-000001", res.InvoiceNumber);
        }

        // 2. Issue Credit Note 1 (AV-2026-000001)
        await using (var seedUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), seedUow);
            var orig = await context.Invoices.Include(i => i.Lines).FirstAsync(i => i.Id == new InvoiceId(origId));
            var cn1 = Invoice.CreateCreditNote(tenantId, orig, new DateOnly(2026, 8, 2), supplier, customer);
            cn1.AddLine(new InvoiceLine(Guid.NewGuid(), "Credit", 1m, 50m, 0.19m));
            context.Invoices.Add(cn1);
            await context.SaveChangesAsync();
            cn1Id = cn1.Id.Value;
        }

        await using (var sp = BuildServiceProvider(tenantId))
        {
            var service = sp.GetRequiredService<IIssueInvoiceService>();
            var res = await service.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, cn1Id));
            Assert.True(res.IsSuccess);
            Assert.Equal("AV-2026-000001", res.InvoiceNumber);
        }

        // 3. Create Credit Note 2 pointing to AV-2026-000001 (a credit note)
        var cn2Id = await InsertDraftCreditNoteRawAsync(
            tenantId,
            supplier,
            customer,
            "AV-2026-000001");

        await using (var sp = BuildServiceProvider(tenantId))
        {
            var service = sp.GetRequiredService<IIssueInvoiceService>();
            var ex = await Assert.ThrowsAsync<CreditNoteValidationException>(() =>
                service.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, cn2Id)));
            Assert.Contains("is a credit note", ex.Message);
        }
    }

    [Fact]
    public async Task ValidateCreditNote_AgainstRejectedInvoice_ThrowsValidationException()
    {
        var tenantId = TenantId.New();
        var customer = new Customer("Client SARL", "Tunis", "7654321/B/B/M/000");
        var supplier = "1234567/A/A/M/000";

        Guid origId;

        // 1. Issue original invoice and advance it to Rejected (status = 6)
        await using (var seedUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), seedUow);
            context.TenantProfiles.Add(new TenantProfile(tenantId, "Credit Note Supplier", supplier, "Tunis", DateTimeOffset.UtcNow));
            var orig = Invoice.CreateDraft(tenantId, new DateOnly(2026, 8, 1), supplier, customer);
            orig.AddLine(new InvoiceLine(Guid.NewGuid(), "Item", 1m, 100m, 0.19m));
            context.Invoices.Add(orig);
            await context.SaveChangesAsync();
            origId = orig.Id.Value;
        }

        await using (var sp = BuildServiceProvider(tenantId))
        {
            var service = sp.GetRequiredService<IIssueInvoiceService>();
            var res = await service.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, origId));
            Assert.True(res.IsSuccess);
        }

        // Transition: Issued -> Signed -> Submitted -> Rejected
        await using (var uow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), uow);
            var invoice = await context.Invoices.FirstAsync(i => i.Id == new InvoiceId(origId));
            var now = DateTimeOffset.UtcNow;

            invoice.AttachSignedDocument([1, 2, 3], now);
            await context.SaveChangesAsync();

            invoice.MarkSubmitted(now);
            await context.SaveChangesAsync();

            invoice.Reject("Rejected by TTN", now);
            await context.SaveChangesAsync();
        }

        // 2. Create credit note referencing FAC-2026-000001 (now Rejected)
        var cnId = await InsertDraftCreditNoteRawAsync(
            tenantId,
            supplier,
            customer,
            "FAC-2026-000001");

        await using (var sp = BuildServiceProvider(tenantId))
        {
            var service = sp.GetRequiredService<IIssueInvoiceService>();
            var ex = await Assert.ThrowsAsync<CreditNoteValidationException>(() =>
                service.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, cnId)));
            Assert.Contains("Draft/Rejected", ex.Message);
        }
    }

    [Fact]
    public async Task ValidateCreditNote_OutsideTransaction_ThrowsInvalidOperationException()
    {
        var tenantId = TenantId.New();
        var customer = new Customer("Client SARL", "Tunis", "7654321/B/B/M/000");
        var supplier = "1234567/A/A/M/000";

        Guid origId;
        await using (var seedUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), seedUow);
            context.TenantProfiles.Add(new TenantProfile(tenantId, "Credit Note Supplier", supplier, "Tunis", DateTimeOffset.UtcNow));
            var orig = Invoice.CreateDraft(tenantId, new DateOnly(2026, 8, 1), supplier, customer);
            orig.AddLine(new InvoiceLine(Guid.NewGuid(), "Item", 1m, 100m, 0.19m));
            context.Invoices.Add(orig);
            await context.SaveChangesAsync();
            origId = orig.Id.Value;
        }

        await using (var sp = BuildServiceProvider(tenantId))
        {
            var service = sp.GetRequiredService<IIssueInvoiceService>();
            var res = await service.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, origId));
            Assert.True(res.IsSuccess);
        }

        Invoice cn;
        await using (var seedUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), seedUow);
            var orig = await context.Invoices.Include(i => i.Lines).FirstAsync(i => i.Id == new InvoiceId(origId));
            cn = Invoice.CreateCreditNote(tenantId, orig, new DateOnly(2026, 8, 2), supplier, customer);
            cn.AddLine(new InvoiceLine(Guid.NewGuid(), "Credit", 1m, 50m, 0.19m));
        }

        await using var spCall = BuildServiceProvider(tenantId);
        var issueService = (IssueInvoiceService)spCall.GetRequiredService<IIssueInvoiceService>();

        // Call without active transaction
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            issueService.ValidateCreditNoteCumulativeAmountAsync(cn, CancellationToken.None));

        Assert.Contains("outside an active transaction", ex.Message);
    }

    [Fact]
    public async Task UnitOfWork_TransactionIsolationLevel_IsReadCommitted()
    {
        await using var uow = new UnitOfWork(_fixture.ConnectionString);
        await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(TenantId.New()), uow);
        await uow.BeginTransactionAsync();

        Assert.NotNull(context.Database.CurrentTransaction);
        var dbTx = context.Database.CurrentTransaction.GetDbTransaction();
        Assert.Equal(System.Data.IsolationLevel.ReadCommitted, dbTx.IsolationLevel);

        await using var cmd = uow.Connection.CreateCommand();
        cmd.Transaction = dbTx;
        cmd.CommandText = "SHOW transaction_isolation;";
        var isolation = await cmd.ExecuteScalarAsync();
        Assert.Equal("read committed", isolation?.ToString());
    }

    private async Task<Guid> InsertDraftCreditNoteRawAsync(
        TenantId tenantId,
        string supplier,
        Customer customer,
        string originalInvoiceNumber)
    {
        var cnId = Guid.NewGuid();
        var lineId = Guid.NewGuid();

        await using var conn = new Npgsql.NpgsqlConnection(_fixture.ConnectionString);
        await conn.OpenAsync();

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = @"
INSERT INTO invoicing.invoices (
    id, tenant_id, kind, status, issue_date, supplier_matricule_fiscal,
    customer_name, customer_address, customer_matricule_fiscal, original_invoice_number
) VALUES (
    @id, @tenantId, 2, 1, '2026-08-02', @supplier,
    @custName, @custAddr, @custMatricule, @origNum
);
INSERT INTO invoicing.invoice_lines (
    id, invoice_id, description, quantity, unit_price_excl_tax, vat_rate, tenant_id
) VALUES (
    @lineId, @id, 'Refund line', 1.000, 50.000, 0.1900, @tenantId
);";
            cmd.Parameters.AddWithValue("@id", cnId);
            cmd.Parameters.AddWithValue("@tenantId", tenantId.Value);
            cmd.Parameters.AddWithValue("@supplier", supplier);
            cmd.Parameters.AddWithValue("@custName", customer.Name);
            cmd.Parameters.AddWithValue("@custAddr", customer.Address);
            cmd.Parameters.AddWithValue("@custMatricule", (object?)customer.MatriculeFiscal ?? DBNull.Value);
            cmd.Parameters.AddWithValue("@origNum", originalInvoiceNumber);
            cmd.Parameters.AddWithValue("@lineId", lineId);
            await cmd.ExecuteNonQueryAsync();
        }

        return cnId;
    }

    private sealed class SimpleTenantContext : ITenantContext
    {
        public TenantId CurrentTenantId { get; }
        public SimpleTenantContext(TenantId tenantId) => CurrentTenantId = tenantId;
    }
}
