namespace TunisiaEInvoicing.Invoicing.IntegrationTests;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Persistence;
using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Persistence;
using TunisiaEInvoicing.Modules.Taxation;
using TunisiaEInvoicing.Modules.Taxation.Contracts;
using Xunit;

[Collection(PostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class InvoicePersistenceTests
{
    private readonly PostgresFixture _fixture;
    private readonly IMatriculeFiscalValidator _validator;
    private readonly ITaxCalculator _taxCalculator;

    public InvoicePersistenceTests(PostgresFixture fixture)
    {
        _fixture = fixture;

        var services = new ServiceCollection();
        services.AddScoped<IUnitOfWork>(_ => new UnitOfWork(fixture.ConnectionString));
        services.AddTaxationModule();
        var sp = services.BuildServiceProvider();

        _validator = sp.GetRequiredService<IMatriculeFiscalValidator>();
        _taxCalculator = sp.GetRequiredService<ITaxCalculator>();
    }

    [Fact]
    public void ModelSnapshot_HasNoPendingModelChanges()
    {
        var options = new DbContextOptionsBuilder<InvoicingDbContext>()
            .UseNpgsql(_fixture.ConnectionString)
            .Options;

        using var context = new InvoicingDbContext(options, new SimpleTenantContext(TenantId.Empty));
        Assert.False(context.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task RehydratedInvoice_PreservesContentHash_AndVerifiesSuccessfully()
    {
        var tenantId = TenantId.New();
        var tenantContext = new SimpleTenantContext(tenantId);
        await using var uow = new UnitOfWork(_fixture.ConnectionString);
        await using var context = _fixture.CreateInvoicingContext(tenantContext, uow);

        var customer = new Customer("Acme SARL", "Avenue Habib Bourguiba, Tunis", "7654321/B/B/M/000");
        var invoice = Invoice.CreateDraft(tenantId, new DateOnly(2026, 3, 15), "1234567/A/A/M/000", customer);
        invoice.AddLine(new InvoiceLine(Guid.NewGuid(), "Consulting Services", 2m, 100m, 0.19m));

        context.Invoices.Add(invoice);
        await context.SaveChangesAsync();

        invoice.Issue(new InvoiceNumber("FAC", 2026, 1), DateTimeOffset.UtcNow, _taxCalculator, _validator);
        var originalHash = invoice.ContentHash;
        Assert.NotNull(originalHash);

        await context.SaveChangesAsync();

        await using var readUow = new UnitOfWork(_fixture.ConnectionString);
        await using var readContext = _fixture.CreateInvoicingContext(tenantContext, readUow);

        var reloaded = await readContext.Invoices
            .Include(i => i.Lines)
            .FirstOrDefaultAsync(i => i.Id == invoice.Id);

        Assert.NotNull(reloaded);
        Assert.Equal(originalHash, reloaded.ContentHash);
        Assert.True(reloaded.VerifyContentHash());
        Assert.Single(reloaded.Lines);
        Assert.Equal("Consulting Services", reloaded.Lines[0].Description);
        Assert.NotNull(reloaded.Totals);
        Assert.Equal(200m, reloaded.Totals.TotalExclTax);
        Assert.Equal(38m, reloaded.Totals.TotalVat);
    }

    [Fact]
    public async Task MultiTenancy_TenantCannotReadOtherTenantsInvoicesOrLines()
    {
        var tenantA = TenantId.New();
        var tenantB = TenantId.New();

        await using var uowA = new UnitOfWork(_fixture.ConnectionString);
        await using var contextA = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantA), uowA);

        var customerA = new Customer("Tenant A Client", "Rue A, Tunis", "7654321/B/B/M/000");
        var invoiceA = Invoice.CreateDraft(tenantA, new DateOnly(2026, 3, 15), "1234567/A/A/M/000", customerA);
        invoiceA.AddLine(new InvoiceLine(Guid.NewGuid(), "Service A", 1m, 100m, 0.19m));

        contextA.Invoices.Add(invoiceA);
        await contextA.SaveChangesAsync();

        await using var uowB = new UnitOfWork(_fixture.ConnectionString);
        await using var contextB = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantB), uowB);

        var invoiceFound = await contextB.Invoices.FirstOrDefaultAsync(i => i.Id == invoiceA.Id);
        Assert.Null(invoiceFound);

        var linesCount = await contextB.InvoiceLines.CountAsync();
        Assert.Equal(0, linesCount);
    }

    [Fact]
    public async Task AdministrativeQuery_WithIgnoreQueryFilters_CanReadCrossTenantInvoices()
    {
        var tenantA = TenantId.New();
        var tenantB = TenantId.New();

        await using var uowA = new UnitOfWork(_fixture.ConnectionString);
        await using var contextA = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantA), uowA);
        var invoiceA = Invoice.CreateDraft(tenantA, new DateOnly(2026, 3, 15), "1234567/A/A/M/000", new Customer("A", "Address A"));
        contextA.Invoices.Add(invoiceA);
        await contextA.SaveChangesAsync();

        await using var uowB = new UnitOfWork(_fixture.ConnectionString);
        await using var contextB = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantB), uowB);
        var invoiceB = Invoice.CreateDraft(tenantB, new DateOnly(2026, 3, 15), "1234567/A/A/M/000", new Customer("B", "Address B"));
        contextB.Invoices.Add(invoiceB);
        await contextB.SaveChangesAsync();

        await using var adminUow = new UnitOfWork(_fixture.ConnectionString);
        await using var adminContext = _fixture.CreateInvoicingContext(new SimpleTenantContext(TenantId.Empty), adminUow);
        var handler = new AdministrativeInvoiceQueryHandler(adminContext);
        var allInvoices = await handler.GetAllInvoicesUnfilteredAsync();

        Assert.Contains(allInvoices, i => i.Id == invoiceA.Id);
        Assert.Contains(allInvoices, i => i.Id == invoiceB.Id);
    }

    [Fact]
    public async Task Concurrency_ConcurrentUpdate_ThrowsDbUpdateConcurrencyException()
    {
        var tenantId = TenantId.New();
        var tenantContext = new SimpleTenantContext(tenantId);

        await using var setupUow = new UnitOfWork(_fixture.ConnectionString);
        await using var setupContext = _fixture.CreateInvoicingContext(tenantContext, setupUow);

        var customer = new Customer("Acme", "Tunis");
        var invoice = Invoice.CreateDraft(tenantId, new DateOnly(2026, 3, 15), "1234567/A/A/M/000", customer);
        setupContext.Invoices.Add(invoice);
        await setupContext.SaveChangesAsync();

        await using var client1Uow = new UnitOfWork(_fixture.ConnectionString);
        await using var client2Uow = new UnitOfWork(_fixture.ConnectionString);
        await using var client1Context = _fixture.CreateInvoicingContext(tenantContext, client1Uow);
        await using var client2Context = _fixture.CreateInvoicingContext(tenantContext, client2Uow);

        var inv1 = await client1Context.Invoices.FirstAsync(i => i.Id == invoice.Id);
        var inv2 = await client2Context.Invoices.FirstAsync(i => i.Id == invoice.Id);

        inv1.SetCustomer(new Customer("Acme Client 1", "Rue 1, Tunis"));
        await client1Context.SaveChangesAsync();

        inv2.SetCustomer(new Customer("Acme Client 2", "Rue 2, Tunis"));

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(async () =>
        {
            await client2Context.SaveChangesAsync();
        });
    }

    [Fact]
    public async Task Constraints_DuplicateNumber_WithinSameTenant_ThrowsDbUpdateException()
    {
        var tenantId = TenantId.New();
        var tenantContext = new SimpleTenantContext(tenantId);

        await using var uow = new UnitOfWork(_fixture.ConnectionString);
        await using var context = _fixture.CreateInvoicingContext(tenantContext, uow);

        var customer1 = new Customer("Client 1", "Tunis", "7654321/B/B/M/000");
        var customer2 = new Customer("Client 2", "Tunis", "7654321/B/B/M/000");
        var invoice1 = Invoice.CreateDraft(tenantId, new DateOnly(2026, 3, 15), "1234567/A/A/M/000", customer1);
        var invoice2 = Invoice.CreateDraft(tenantId, new DateOnly(2026, 3, 15), "1234567/A/A/M/000", customer2);

        invoice1.AddLine(new InvoiceLine(Guid.NewGuid(), "Service 1", 1m, 100m, 0.19m));
        invoice2.AddLine(new InvoiceLine(Guid.NewGuid(), "Service 2", 1m, 100m, 0.19m));

        context.Invoices.Add(invoice1);
        context.Invoices.Add(invoice2);
        await context.SaveChangesAsync();

        var sharedNumber = new InvoiceNumber("FAC", 2026, 42);
        invoice1.Issue(sharedNumber, DateTimeOffset.UtcNow, _taxCalculator, _validator);
        await context.SaveChangesAsync();

        invoice2.Issue(sharedNumber, DateTimeOffset.UtcNow, _taxCalculator, _validator);
        var ex = await Assert.ThrowsAsync<DbUpdateException>(async () =>
        {
            await context.SaveChangesAsync();
        });

        Assert.IsType<PostgresException>(ex.InnerException);
        var pgEx = (PostgresException)ex.InnerException;
        Assert.Equal("23505", pgEx.SqlState); // unique_violation
    }

    [Fact]
    public async Task Constraints_SameNumber_AcrossDifferentTenants_Succeeds()
    {
        var tenantA = TenantId.New();
        var tenantB = TenantId.New();

        var customerA = new Customer("Client A", "Tunis", "7654321/B/B/M/000");
        var customerB = new Customer("Client B", "Sousse", "7654321/B/B/M/000");

        var invoiceA = Invoice.CreateDraft(tenantA, new DateOnly(2026, 3, 15), "1234567/A/A/M/000", customerA);
        var invoiceB = Invoice.CreateDraft(tenantB, new DateOnly(2026, 3, 15), "1234567/A/A/M/000", customerB);

        invoiceA.AddLine(new InvoiceLine(Guid.NewGuid(), "Service A", 1m, 100m, 0.19m));
        invoiceB.AddLine(new InvoiceLine(Guid.NewGuid(), "Service B", 1m, 100m, 0.19m));

        await using var uowA = new UnitOfWork(_fixture.ConnectionString);
        await using var contextA = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantA), uowA);
        contextA.Invoices.Add(invoiceA);
        await contextA.SaveChangesAsync();

        var sharedNumber = new InvoiceNumber("FAC", 2026, 100);
        invoiceA.Issue(sharedNumber, DateTimeOffset.UtcNow, _taxCalculator, _validator);
        await contextA.SaveChangesAsync();

        await using var uowB = new UnitOfWork(_fixture.ConnectionString);
        await using var contextB = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantB), uowB);
        contextB.Invoices.Add(invoiceB);
        await contextB.SaveChangesAsync();

        invoiceB.Issue(sharedNumber, DateTimeOffset.UtcNow, _taxCalculator, _validator);
        var ex = await Record.ExceptionAsync(async () => await contextB.SaveChangesAsync());
        Assert.Null(ex);
    }

    [Fact]
    public async Task SharedUnitOfWork_AtomicCommit_PersistsAcrossBothDbContexts()
    {
        var tenantId = TenantId.New();
        var invoiceId = Guid.NewGuid();
        var auditId = Guid.NewGuid();

        await using (var uow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var invoicingContext = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), uow);
            await using var auditContext = _fixture.CreateAuditContext(uow);

            await uow.BeginTransactionAsync();

            var customer = new Customer("Client Atomic", "Tunis");
            var invoice = Invoice.CreateDraft(tenantId, new DateOnly(2026, 3, 15), "1234567/A/A/M/000", customer);
            invoicingContext.Invoices.Add(invoice);
            await invoicingContext.SaveChangesAsync();

            var auditLog = new AuditLogEntry
            {
                Id = auditId,
                TenantId = tenantId.Value,
                EntityType = "Invoice",
                EntityId = invoice.Id.Value.ToString(),
                Action = "InvoiceDraftCreated",
                Details = "Integration test audit row",
                CreatedAt = DateTimeOffset.UtcNow
            };
            auditContext.AuditLogs.Add(auditLog);
            await auditContext.SaveChangesAsync();

            await uow.CommitAsync();
            invoiceId = invoice.Id.Value;
        }

        // Verify in independent contexts that BOTH rows exist
        await using (var verifyUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var verifyInvoicingContext = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), verifyUow);
            await using var verifyAuditContext = _fixture.CreateAuditContext(verifyUow);

            var savedInvoice = await verifyInvoicingContext.Invoices.FirstOrDefaultAsync(i => i.Id == new InvoiceId(invoiceId));
            var savedAudit = await verifyAuditContext.AuditLogs.FirstOrDefaultAsync(a => a.Id == auditId);

            Assert.NotNull(savedInvoice);
            Assert.NotNull(savedAudit);
            Assert.Equal("InvoiceDraftCreated", savedAudit.Action);
        }
    }

    [Fact]
    public async Task SharedUnitOfWork_AtomicRollback_RollsBackAcrossBothDbContexts()
    {
        var tenantId = TenantId.New();
        var invoiceId = Guid.NewGuid();
        var auditId = Guid.NewGuid();

        await using (var uow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var invoicingContext = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), uow);
            await using var auditContext = _fixture.CreateAuditContext(uow);

            await uow.BeginTransactionAsync();

            var customer = new Customer("Client Rollback", "Tunis");
            var invoice = Invoice.CreateDraft(tenantId, new DateOnly(2026, 3, 15), "1234567/A/A/M/000", customer);
            invoicingContext.Invoices.Add(invoice);
            await invoicingContext.SaveChangesAsync();

            var auditLog = new AuditLogEntry
            {
                Id = auditId,
                TenantId = tenantId.Value,
                EntityType = "Invoice",
                EntityId = invoice.Id.Value.ToString(),
                Action = "InvoiceDraftAttempted",
                Details = "Rollback test",
                CreatedAt = DateTimeOffset.UtcNow
            };
            auditContext.AuditLogs.Add(auditLog);
            await auditContext.SaveChangesAsync();

            invoiceId = invoice.Id.Value;

            // Roll back the atomic unit of work
            await uow.RollbackAsync();
        }

        // Verify in independent contexts that NEITHER row was persisted
        await using (var verifyUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var verifyInvoicingContext = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), verifyUow);
            await using var verifyAuditContext = _fixture.CreateAuditContext(verifyUow);

            var savedInvoice = await verifyInvoicingContext.Invoices.FirstOrDefaultAsync(i => i.Id == new InvoiceId(invoiceId));
            var savedAudit = await verifyAuditContext.AuditLogs.FirstOrDefaultAsync(a => a.Id == auditId);

            Assert.Null(savedInvoice);
            Assert.Null(savedAudit);
        }
    }

    private sealed class SimpleTenantContext : ITenantContext
    {
        public TenantId CurrentTenantId { get; }
        public SimpleTenantContext(TenantId tenantId) => CurrentTenantId = tenantId;
    }
}
