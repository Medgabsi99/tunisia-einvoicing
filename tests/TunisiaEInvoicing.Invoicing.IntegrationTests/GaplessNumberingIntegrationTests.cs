namespace TunisiaEInvoicing.Invoicing.IntegrationTests;

using System.Collections.Concurrent;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Persistence;
using TunisiaEInvoicing.Modules.Taxation;
using TunisiaEInvoicing.Modules.Taxation.Contracts;
using Xunit;

[Collection(PostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class GaplessNumberingIntegrationTests
{
    private readonly PostgresFixture _fixture;

    public GaplessNumberingIntegrationTests(PostgresFixture fixture)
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
    public async Task ConcurrentIssues_FiftyThreads_ProduceSequentialNumbersWithoutGapsOrDuplicates()
    {
        var tenantId = TenantId.New();
        const int count = 50;
        var invoiceIds = new List<Guid>();

        // Pre-create 50 drafts + tenant supplier profile
        await using (var seedUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var seedContext = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), seedUow);
            seedContext.TenantProfiles.Add(new TenantProfile(tenantId, "50-Thread Supplier SARL", "1234567/A/A/M/000", "Tunis", DateTimeOffset.UtcNow));
            var customer = new Customer("Concurrent Test SARL", "Avenue Habib Bourguiba, Tunis", "7654321/B/B/M/000");

            for (var i = 0; i < count; i++)
            {
                var cust = new Customer("Concurrent Test SARL", "Avenue Habib Bourguiba, Tunis", "7654321/B/B/M/000");
                var draft = Invoice.CreateDraft(tenantId, new DateOnly(2026, 6, 1), "1234567/A/A/M/000", cust);
                draft.AddLine(new InvoiceLine(Guid.NewGuid(), $"Item {i + 1}", 1m, 100m, 0.19m));
                seedContext.Invoices.Add(draft);
                invoiceIds.Add(draft.Id.Value);
            }

            await seedContext.SaveChangesAsync();
        }

        // Issue 50 invoices concurrently across 50 separate threads/services
        var results = new ConcurrentBag<string>();

        var tasks = invoiceIds.Select(async id =>
        {
            await using var sp = BuildServiceProvider(tenantId);
            var issueService = sp.GetRequiredService<IIssueInvoiceService>();
            var res = await issueService.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, id));
            Assert.True(res.IsSuccess, res.Error);
            results.Add(res.InvoiceNumber!);
        });

        await Task.WhenAll(tasks);

        Assert.Equal(count, results.Count);

        // Parse allocated sequence values
        var allocatedSequenceNumbers = results
            .Select(num => InvoiceNumber.Parse(num).Value)
            .Select(formatted => int.Parse(formatted.Split('-')[2], System.Globalization.CultureInfo.InvariantCulture))
            .OrderBy(n => n)
            .ToList();

        // Must be exactly 1, 2, ..., 50 with no gaps and no duplicates
        for (var i = 0; i < count; i++)
        {
            Assert.Equal(i + 1, allocatedSequenceNumbers[i]);
        }
    }

    [Fact]
    public async Task InjectedFailureAfterAllocation_RollsBack_AndReusesAllocatedNumber()
    {
        var tenantId = TenantId.New();
        var customer = new Customer("Rollback Reuse SARL", "Tunis", "7654321/B/B/M/000");
        var fiscalYear = 2026;

        Guid draft1Id;
        Guid draft2Id;

        await using (var seedUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), seedUow);
            context.TenantProfiles.Add(new TenantProfile(tenantId, "Reuse Supplier SARL", "1234567/A/A/M/000", "Tunis", DateTimeOffset.UtcNow));

            var draft1 = Invoice.CreateDraft(tenantId, new DateOnly(fiscalYear, 5, 10), "1234567/A/A/M/000", new Customer("Rollback Reuse SARL", "Tunis", "7654321/B/B/M/000"));
            draft1.AddLine(new InvoiceLine(Guid.NewGuid(), "Line 1", 1m, 100m, 0.19m));
            context.Invoices.Add(draft1);

            var draft2 = Invoice.CreateDraft(tenantId, new DateOnly(fiscalYear, 5, 10), "1234567/A/A/M/000", new Customer("Rollback Reuse SARL", "Tunis", "7654321/B/B/M/000"));
            draft2.AddLine(new InvoiceLine(Guid.NewGuid(), "Line 2", 1m, 200m, 0.19m));
            context.Invoices.Add(draft2);

            await context.SaveChangesAsync();
            draft1Id = draft1.Id.Value;
            draft2Id = draft2.Id.Value;
        }

        // Simulate failure on draft1 inside transaction after allocating number
        await using (var failUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await failUow.BeginTransactionAsync();
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), failUow);
            var allocator = new PostgresNumberSequenceAllocator(context);

            var allocated1 = await allocator.AllocateNextAsync(tenantId, "FAC", fiscalYear);
            Assert.Equal(1, allocated1);

            // Injected failure occurs: rollback transaction!
            await failUow.RollbackAsync();
        }

        // Next issuance for draft2 must reuse number 1
        await using (var sp = BuildServiceProvider(tenantId))
        {
            var issueService = sp.GetRequiredService<IIssueInvoiceService>();
            var res2 = await issueService.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, draft2Id));

            Assert.True(res2.IsSuccess, res2.Error);
            Assert.Equal("FAC-2026-000001", res2.InvoiceNumber);
        }
    }

    [Fact]
    public async Task IndependentTenantsAndSeries_AllocateIndependently()
    {
        var tenantA = TenantId.New();
        var tenantB = TenantId.New();

        await using var uow = new UnitOfWork(_fixture.ConnectionString);
        await uow.BeginTransactionAsync();

        await using var contextA = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantA), uow);
        var allocatorA = new PostgresNumberSequenceAllocator(contextA);

        // Tenant A: FAC -> 1
        var aFac1 = await allocatorA.AllocateNextAsync(tenantA, "FAC", 2026);
        Assert.Equal(1, aFac1);

        // Tenant A: AV -> 1
        var aAv1 = await allocatorA.AllocateNextAsync(tenantA, "AV", 2026);
        Assert.Equal(1, aAv1);

        // Tenant B: FAC -> 1
        await using var contextB = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantB), uow);
        var allocatorB = new PostgresNumberSequenceAllocator(contextB);
        var bFac1 = await allocatorB.AllocateNextAsync(tenantB, "FAC", 2026);
        Assert.Equal(1, bFac1);

        // Tenant A: FAC -> 2
        var aFac2 = await allocatorA.AllocateNextAsync(tenantA, "FAC", 2026);
        Assert.Equal(2, aFac2);

        await uow.CommitAsync();
    }

    [Fact]
    public async Task RejectedInvoice_RetainsAllocatedNumber()
    {
        var tenantId = TenantId.New();
        var customer = new Customer("A09 Test SARL", "Tunis", "7654321/B/B/M/000");

        Guid inv1Id;
        Guid inv2Id;

        await using (var seedUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), seedUow);
            context.TenantProfiles.Add(new TenantProfile(tenantId, "A09 Supplier SARL", "1234567/A/A/M/000", "Tunis", DateTimeOffset.UtcNow));

            var inv1 = Invoice.CreateDraft(tenantId, new DateOnly(2026, 7, 1), "1234567/A/A/M/000", new Customer("A09 Test SARL", "Tunis", "7654321/B/B/M/000"));
            inv1.AddLine(new InvoiceLine(Guid.NewGuid(), "Line 1", 1m, 100m, 0.19m));
            context.Invoices.Add(inv1);

            var inv2 = Invoice.CreateDraft(tenantId, new DateOnly(2026, 7, 1), "1234567/A/A/M/000", new Customer("A09 Test SARL", "Tunis", "7654321/B/B/M/000"));
            inv2.AddLine(new InvoiceLine(Guid.NewGuid(), "Line 2", 1m, 200m, 0.19m));
            context.Invoices.Add(inv2);

            await context.SaveChangesAsync();
            inv1Id = inv1.Id.Value;
            inv2Id = inv2.Id.Value;
        }

        // Issue Invoice 1 -> FAC-2026-000001
        await using (var sp1 = BuildServiceProvider(tenantId))
        {
            var issueService = sp1.GetRequiredService<IIssueInvoiceService>();
            var res1 = await issueService.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, inv1Id));
            Assert.True(res1.IsSuccess);
            Assert.Equal("FAC-2026-000001", res1.InvoiceNumber);
        }

        // Progress Invoice 1: Issued -> Signed -> Submitted -> Rejected
        await using (var uow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), uow);
            var invoice1 = await context.Invoices.FirstAsync(i => i.Id == new InvoiceId(inv1Id));

            invoice1.AttachSignedDocument([1, 2, 3], DateTimeOffset.UtcNow);
            await context.SaveChangesAsync();

            invoice1.MarkSubmitted(DateTimeOffset.UtcNow);
            await context.SaveChangesAsync();

            invoice1.Reject("TTN Rejected: Simulated gateway rejection [A09 / OPEN question 5]", DateTimeOffset.UtcNow);
            await context.SaveChangesAsync();

            Assert.Equal(InvoiceStatus.Rejected, invoice1.Status);
            Assert.Equal("FAC-2026-000001", invoice1.Number!.Value);
        }

        // Issue Invoice 2 -> Must be FAC-2026-000002, keeping uninterrupted sequence
        await using (var sp2 = BuildServiceProvider(tenantId))
        {
            var issueService = sp2.GetRequiredService<IIssueInvoiceService>();
            var res2 = await issueService.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, inv2Id));
            Assert.True(res2.IsSuccess);
            Assert.Equal("FAC-2026-000002", res2.InvoiceNumber);
        }
    }

    [Fact]
    public async Task AllocateNext_Exceeding999999_ThrowsNumberSequenceOverflowException()
    {
        var tenantId = TenantId.New();

        await using var uow = new UnitOfWork(_fixture.ConnectionString);
        await uow.BeginTransactionAsync();
        await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), uow);

        await context.Database.ExecuteSqlRawAsync(
            "INSERT INTO invoicing.number_sequences (tenant_id, series, fiscal_year, last_value) VALUES ({0}, 'FAC', 2026, 999999)",
            tenantId.Value);

        var allocator = new PostgresNumberSequenceAllocator(context);

        await Assert.ThrowsAsync<NumberSequenceOverflowException>(() =>
            allocator.AllocateNextAsync(tenantId, "FAC", 2026));
    }

    private sealed class SimpleTenantContext : ITenantContext
    {
        public TenantId CurrentTenantId { get; }
        public SimpleTenantContext(TenantId tenantId) => CurrentTenantId = tenantId;
    }
}

