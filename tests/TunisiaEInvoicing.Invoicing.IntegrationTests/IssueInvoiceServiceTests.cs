namespace TunisiaEInvoicing.Invoicing.IntegrationTests;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Audit.Persistence;
using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Persistence;
using TunisiaEInvoicing.Modules.Taxation;
using TunisiaEInvoicing.Modules.Taxation.Contracts;
using Xunit;

[Collection(PostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class IssueInvoiceServiceTests
{
    private readonly PostgresFixture _fixture;

    public IssueInvoiceServiceTests(PostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private ServiceProvider BuildServiceProvider(TenantId tenantId, IAuditLogWriter? customAuditWriter = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ISystemClock, SystemClock>();
        services.AddScoped<ITenantContext>(_ => new SimpleTenantContext(tenantId));
        services.AddScoped<IUnitOfWork>(_ => new UnitOfWork(_fixture.ConnectionString));

        services.AddInvoicingModule();
        services.AddTaxationModule();
        services.AddAuditModule();

        if (customAuditWriter is not null)
        {
            services.AddScoped<IAuditLogWriter>(_ => customAuditWriter);
        }

        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task IssueInvoice_Success_CommitsInvoiceAuditAndOutboxAtomically()
    {
        var tenantId = TenantId.New();
        Guid draftId;

        await using (var seedUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), seedUow);
            var customer = new Customer("Atomic Success SARL", "Tunis", "7654321/B/B/M/000");
            var draft = Invoice.CreateDraft(tenantId, new DateOnly(2026, 4, 1), "1234567/A/A/M/000", customer);
            draft.AddLine(new InvoiceLine(Guid.NewGuid(), "Consulting Services", 1m, 1000m, 0.19m));
            context.Invoices.Add(draft);
            await context.SaveChangesAsync();
            draftId = draft.Id.Value;
        }

        // Execute Issue via Application Service
        await using (var sp = BuildServiceProvider(tenantId))
        {
            var issueService = sp.GetRequiredService<IIssueInvoiceService>();
            var result = await issueService.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, draftId));

            Assert.True(result.IsSuccess, result.Error);
            Assert.Equal("FAC-2026-000001", result.InvoiceNumber);
        }

        // Verify across independent DbContexts that all three rows exist
        await using (var verifyUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var invoicingContext = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), verifyUow);
            await using var auditContext = _fixture.CreateAuditContext(verifyUow);

            // 1. Invoice persisted in Issued status with assigned number
            var invoice = await invoicingContext.Invoices
                .Include(i => i.Lines)
                .FirstOrDefaultAsync(i => i.Id == new InvoiceId(draftId));

            Assert.NotNull(invoice);
            Assert.Equal(InvoiceStatus.Issued, invoice.Status);
            Assert.Equal("FAC-2026-000001", invoice.Number!.Value);
            Assert.NotNull(invoice.ContentHash);

            // 2. Audit entry persisted in audit.audit_logs
            var audit = await auditContext.AuditLogs
                .FirstOrDefaultAsync(a => a.TenantId == tenantId.Value && a.EntityId == draftId.ToString());

            Assert.NotNull(audit);
            Assert.Equal("Issued", audit.Action);

            // 3. Outbox entry persisted in invoicing.outbox_messages
            var outboxMessages = await invoicingContext.OutboxMessages
                .Where(o => o.Type == "InvoiceIssued")
                .ToListAsync();
            var outbox = outboxMessages.FirstOrDefault(o => o.Payload.Contains(draftId.ToString()));

            Assert.NotNull(outbox);
            Assert.Null(outbox.ProcessedAt);
        }
    }

    [Fact]
    public async Task IssueInvoice_FailureInAuditOrOutbox_RollsBackInvoiceAndNumber()
    {
        var tenantId = TenantId.New();
        Guid draft1Id;
        Guid draft2Id;

        await using (var seedUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), seedUow);
            var customer = new Customer("Failing Audit SARL", "Tunis", "7654321/B/B/M/000");

            var draft1 = Invoice.CreateDraft(tenantId, new DateOnly(2026, 4, 1), "1234567/A/A/M/000", new Customer("Failing Audit SARL", "Tunis", "7654321/B/B/M/000"));
            draft1.AddLine(new InvoiceLine(Guid.NewGuid(), "Failing line", 1m, 100m, 0.19m));
            context.Invoices.Add(draft1);

            var draft2 = Invoice.CreateDraft(tenantId, new DateOnly(2026, 4, 1), "1234567/A/A/M/000", new Customer("Failing Audit SARL", "Tunis", "7654321/B/B/M/000"));
            draft2.AddLine(new InvoiceLine(Guid.NewGuid(), "Success line", 1m, 100m, 0.19m));
            context.Invoices.Add(draft2);

            await context.SaveChangesAsync();
            draft1Id = draft1.Id.Value;
            draft2Id = draft2.Id.Value;
        }

        // 1. Issue with failing audit writer
        var failingAuditWriter = new FaultyAuditLogWriter();
        await using (var spFailing = BuildServiceProvider(tenantId, failingAuditWriter))
        {
            var issueService = spFailing.GetRequiredService<IIssueInvoiceService>();
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                issueService.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, draft1Id)));
        }

        // Verify draft1 was NOT issued and still remains in Draft
        await using (var verifyUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), verifyUow);
            var draft1 = await context.Invoices.FirstOrDefaultAsync(i => i.Id == new InvoiceId(draft1Id));

            Assert.NotNull(draft1);
            Assert.Equal(InvoiceStatus.Draft, draft1.Status);
            Assert.Null(draft1.Number);
        }

        // 2. Issue draft2 with normal service: must receive sequence number 1 (rolled back number was reused)
        await using (var spNormal = BuildServiceProvider(tenantId))
        {
            var issueService = spNormal.GetRequiredService<IIssueInvoiceService>();
            var result = await issueService.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, draft2Id));

            Assert.True(result.IsSuccess);
            Assert.Equal("FAC-2026-000001", result.InvoiceNumber);
        }
    }

    [Fact]
    public async Task IssueInvoice_CrossTenantAccess_ThrowsException()
    {
        var tenantA = TenantId.New();
        var tenantB = TenantId.New();
        Guid invoiceAId;

        await using (var seedUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantA), seedUow);
            var customer = new Customer("Tenant A SARL", "Tunis", "7654321/B/B/M/000");
            var draft = Invoice.CreateDraft(tenantA, new DateOnly(2026, 4, 1), "1234567/A/A/M/000", customer);
            draft.AddLine(new InvoiceLine(Guid.NewGuid(), "Line", 1m, 100m, 0.19m));
            context.Invoices.Add(draft);
            await context.SaveChangesAsync();
            invoiceAId = draft.Id.Value;
        }

        // Tenant B attempts to issue Tenant A's invoice: command tenant mismatch
        await using (var spB = BuildServiceProvider(tenantB))
        {
            var issueService = spB.GetRequiredService<IIssueInvoiceService>();

            // If command claims tenantA while context is tenantB: throws InvalidOperationException
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                issueService.IssueInvoiceAsync(new IssueInvoiceCommand(tenantA.Value, invoiceAId)));

            // If command claims tenantB for tenantA's invoice: invoice not found under tenant query filter
            var res = await issueService.IssueInvoiceAsync(new IssueInvoiceCommand(tenantB.Value, invoiceAId));
            Assert.False(res.IsSuccess);
            Assert.Contains("not found", res.Error);
        }
    }

    private sealed class FaultyAuditLogWriter : IAuditLogWriter
    {
        public Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            throw new InvalidOperationException("Simulated audit write failure for atomicity testing.");
        }
    }

    private sealed class SimpleTenantContext : ITenantContext
    {
        public TenantId CurrentTenantId { get; }
        public SimpleTenantContext(TenantId tenantId) => CurrentTenantId = tenantId;
    }
}
