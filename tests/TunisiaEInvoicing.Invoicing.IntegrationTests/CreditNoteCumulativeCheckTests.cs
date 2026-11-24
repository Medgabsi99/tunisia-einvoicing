namespace TunisiaEInvoicing.Invoicing.IntegrationTests;

using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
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

    private sealed class SimpleTenantContext : ITenantContext
    {
        public TenantId CurrentTenantId { get; }
        public SimpleTenantContext(TenantId tenantId) => CurrentTenantId = tenantId;
    }
}
