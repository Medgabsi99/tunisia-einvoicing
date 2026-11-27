namespace TunisiaEInvoicing.Invoicing.IntegrationTests;

using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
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

    private ServiceProvider BuildServiceProvider(
        TenantId tenantId,
        IAuditLogWriter? customAuditWriter = null,
        IInterceptor? invoicingInterceptor = null)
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
            var descriptor = services.First(d => d.ServiceType == typeof(IAuditLogWriter));
            services.Remove(descriptor);
            services.AddScoped<IAuditLogWriter>(_ => customAuditWriter);
        }

        if (invoicingInterceptor is not null)
        {
            var contextDescriptors = services.Where(d =>
                d.ServiceType == typeof(InvoicingDbContext) ||
                d.ServiceType == typeof(DbContextOptions<InvoicingDbContext>) ||
                d.ServiceType == typeof(DbContextOptions)).ToList();
            foreach (var d in contextDescriptors)
            {
                services.Remove(d);
            }

            services.AddDbContext<InvoicingDbContext>((sp, options) =>
            {
                var uow = sp.GetRequiredService<IUnitOfWork>();
                options.UseNpgsql(uow.Connection, npgsqlOptions =>
                {
                    npgsqlOptions.MigrationsHistoryTable("__EFMigrationsHistory", "invoicing");
                });
                options.AddInterceptors(invoicingInterceptor);
            });
        }

        return services.BuildServiceProvider();
    }

    private ServiceProvider BuildServiceProviderWithAuditDecorator(
        TenantId tenantId,
        Action<FaultyAuditDecorator>? onDecoratorCreated = null)
    {
        var services = new ServiceCollection();
        services.AddSingleton<ISystemClock, SystemClock>();
        services.AddScoped<ITenantContext>(_ => new SimpleTenantContext(tenantId));
        services.AddScoped<IUnitOfWork>(_ => new UnitOfWork(_fixture.ConnectionString));

        services.AddInvoicingModule();
        services.AddTaxationModule();
        services.AddAuditModule();

        var descriptor = services.First(d => d.ServiceType == typeof(IAuditLogWriter));
        services.Remove(descriptor);
        services.AddScoped<FaultyAuditDecorator>(sp =>
        {
            var auditCtx = sp.GetRequiredService<AuditDbContext>();
            var realWriter = new AuditLogWriter(auditCtx);
            var decorator = new FaultyAuditDecorator(realWriter, auditCtx);
            onDecoratorCreated?.Invoke(decorator);
            return decorator;
        });
        services.AddScoped<IAuditLogWriter>(sp => sp.GetRequiredService<FaultyAuditDecorator>());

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
            context.TenantProfiles.Add(new TenantProfile(tenantId, "Atomic Supplier SARL", "1234567/A/A/M/000", "Tunis", DateTimeOffset.UtcNow));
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
            context.TenantProfiles.Add(new TenantProfile(tenantId, "Rollback Supplier SARL", "1234567/A/A/M/000", "Tunis", DateTimeOffset.UtcNow));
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

    [Fact]
    public async Task IssueInvoice_TwoConcurrentCallsOnSameDraft_ExactlyOneSucceedsAndNoGap()
    {
        var tenantId = TenantId.New();
        Guid draft1Id;

        await using (var seedUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), seedUow);
            context.TenantProfiles.Add(new TenantProfile(tenantId, "Concurrent Supplier SARL", "1234567/A/A/M/000", "Tunis", DateTimeOffset.UtcNow));
            var customer = new Customer("Concurrent Draft Client", "Tunis", "7654321/B/B/M/000");
            var draft1 = Invoice.CreateDraft(tenantId, new DateOnly(2026, 4, 1), "1234567/A/A/M/000", customer);
            draft1.AddLine(new InvoiceLine(Guid.NewGuid(), "Line 1", 1m, 100m, 0.19m));
            context.Invoices.Add(draft1);
            await context.SaveChangesAsync();
            draft1Id = draft1.Id.Value;
        }

        var task1 = Task.Run(async () =>
        {
            await using var sp = BuildServiceProvider(tenantId);
            var service = sp.GetRequiredService<IIssueInvoiceService>();
            return await service.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, draft1Id));
        });

        var task2 = Task.Run(async () =>
        {
            await using var sp = BuildServiceProvider(tenantId);
            var service = sp.GetRequiredService<IIssueInvoiceService>();
            return await service.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, draft1Id));
        });

        var results = await Task.WhenAll(task1, task2);
        var success = results.Single(r => r.IsSuccess);
        var failure = results.Single(r => !r.IsSuccess);

        Assert.Equal("FAC-2026-000001", success.InvoiceNumber);
        Assert.True(failure.Error!.Contains("Draft state") || failure.Error.Contains("concurrently modified"));

        // Verify sequence has no gap by issuing a second draft
        Guid draft2Id;
        await using (var seedUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), seedUow);
            var draft2 = Invoice.CreateDraft(tenantId, new DateOnly(2026, 4, 1), "1234567/A/A/M/000", new Customer("Second Client", "Tunis", "7654321/B/B/M/000"));
            draft2.AddLine(new InvoiceLine(Guid.NewGuid(), "Line 2", 1m, 100m, 0.19m));
            context.Invoices.Add(draft2);
            await context.SaveChangesAsync();
            draft2Id = draft2.Id.Value;
        }

        await using (var sp = BuildServiceProvider(tenantId))
        {
            var service = sp.GetRequiredService<IIssueInvoiceService>();
            var res2 = await service.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, draft2Id));
            Assert.True(res2.IsSuccess);
            Assert.Equal("FAC-2026-000002", res2.InvoiceNumber);
        }
    }

    [Fact]
    public async Task IssueInvoice_FailureInAuditWriterDecorator_RollsBackAndNoGapOnRetry()
    {
        var tenantId = TenantId.New();
        Guid draftId;

        await using (var seedUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), seedUow);
            context.TenantProfiles.Add(new TenantProfile(tenantId, "Audit Decorator Supplier", "1234567/A/A/M/000", "Tunis", DateTimeOffset.UtcNow));
            var customer = new Customer("Audit Fail SARL", "Tunis", "7654321/B/B/M/000");
            var draft = Invoice.CreateDraft(tenantId, new DateOnly(2026, 4, 1), "1234567/A/A/M/000", customer);
            draft.AddLine(new InvoiceLine(Guid.NewGuid(), "Line A", 1m, 100m, 0.19m));
            context.Invoices.Add(draft);
            await context.SaveChangesAsync();
            draftId = draft.Id.Value;
        }

        // 1. Issue with decorator throwing after calling the real writer
        FaultyAuditDecorator? decorator = null;
        await using (var spFailing = BuildServiceProviderWithAuditDecorator(tenantId, d => decorator = d))
        {
            var service = spFailing.GetRequiredService<IIssueInvoiceService>();
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, draftId)));
            Assert.Contains("Injected audit writer failure", ex.Message);

            Assert.NotNull(decorator);
            Assert.Equal(1, decorator.AuditRowCountInsideTransaction);
        }

        // 2. Assert against database with raw SQL in a new scope
        await using (var rawConn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await rawConn.OpenAsync();

            // Invoice is still Draft with no number
            await using (var cmd = rawConn.CreateCommand())
            {
                cmd.CommandText = "SELECT status, number FROM invoicing.invoices WHERE id = @id;";
                cmd.Parameters.AddWithValue("@id", draftId);
                await using var reader = await cmd.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal((short)InvoiceStatus.Draft, reader.GetInt16(0));
                Assert.True(reader.IsDBNull(1));
            }

            // number_sequences has no incremented row (last_value unchanged / null)
            await using (var cmd = rawConn.CreateCommand())
            {
                cmd.CommandText = "SELECT last_value FROM invoicing.number_sequences WHERE tenant_id = @t AND series = 'FAC' AND fiscal_year = 2026;";
                cmd.Parameters.AddWithValue("@t", tenantId.Value);
                var val = await cmd.ExecuteScalarAsync();
                Assert.True(val is null or DBNull);
            }

            // audit.audit_logs has no row for the invoice
            await using (var cmd = rawConn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM audit.audit_logs WHERE tenant_id = @t AND entity_id = @id;";
                cmd.Parameters.AddWithValue("@t", tenantId.Value);
                cmd.Parameters.AddWithValue("@id", draftId.ToString());
                var count = Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal(0, count);
            }

            // invoicing.outbox_messages has no row
            await using (var cmd = rawConn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM invoicing.outbox_messages WHERE payload::text LIKE @pattern;";
                cmd.Parameters.AddWithValue("@pattern", $"%{draftId}%");
                var count = Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal(0, count);
            }
        }

        // 3. Issue the same draft again through clean service without injection: receives FAC-2026-000001 (no gap)
        await using (var spClean = BuildServiceProvider(tenantId))
        {
            var service = spClean.GetRequiredService<IIssueInvoiceService>();
            var res = await service.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, draftId));
            Assert.True(res.IsSuccess, res.Error);
            Assert.Equal("FAC-2026-000001", res.InvoiceNumber);
        }
    }

    [Fact]
    public async Task IssueInvoice_FailureInSaveChangesOutboxInterceptor_RollsBackAndNoGapOnRetry()
    {
        var tenantId = TenantId.New();
        Guid draftId;

        await using (var seedUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), seedUow);
            context.TenantProfiles.Add(new TenantProfile(tenantId, "Outbox Interceptor Supplier", "1234567/A/A/M/000", "Tunis", DateTimeOffset.UtcNow));
            var customer = new Customer("Outbox Fail SARL", "Tunis", "7654321/B/B/M/000");
            var draft = Invoice.CreateDraft(tenantId, new DateOnly(2026, 4, 1), "1234567/A/A/M/000", customer);
            draft.AddLine(new InvoiceLine(Guid.NewGuid(), "Line B", 1m, 100m, 0.19m));
            context.Invoices.Add(draft);
            await context.SaveChangesAsync();
            draftId = draft.Id.Value;
        }

        // 1. Issue with interceptor throwing when second SaveChanges contains OutboxMessage
        var outboxInterceptor = new OutboxFailureSaveChangesInterceptor();
        await using (var spFailing = BuildServiceProvider(tenantId, invoicingInterceptor: outboxInterceptor))
        {
            var service = spFailing.GetRequiredService<IIssueInvoiceService>();
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                service.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, draftId)));
            Assert.Contains("Injected outbox SaveChanges failure", ex.Message);

            Assert.Equal(1, outboxInterceptor.ObservedOutboxRowCountInsideTransaction);
        }

        // 2. Assert against database with raw SQL in a new scope
        await using (var rawConn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await rawConn.OpenAsync();

            // Invoice is still Draft with no number
            await using (var cmd = rawConn.CreateCommand())
            {
                cmd.CommandText = "SELECT status, number FROM invoicing.invoices WHERE id = @id;";
                cmd.Parameters.AddWithValue("@id", draftId);
                await using var reader = await cmd.ExecuteReaderAsync();
                Assert.True(await reader.ReadAsync());
                Assert.Equal((short)InvoiceStatus.Draft, reader.GetInt16(0));
                Assert.True(reader.IsDBNull(1));
            }

            // number_sequences has no consumed row
            await using (var cmd = rawConn.CreateCommand())
            {
                cmd.CommandText = "SELECT last_value FROM invoicing.number_sequences WHERE tenant_id = @t AND series = 'FAC' AND fiscal_year = 2026;";
                cmd.Parameters.AddWithValue("@t", tenantId.Value);
                var val = await cmd.ExecuteScalarAsync();
                Assert.True(val is null or DBNull);
            }

            // audit.audit_logs has no row for this invoice
            await using (var cmd = rawConn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM audit.audit_logs WHERE tenant_id = @t AND entity_id = @id;";
                cmd.Parameters.AddWithValue("@t", tenantId.Value);
                cmd.Parameters.AddWithValue("@id", draftId.ToString());
                var count = Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal(0, count);
            }

            // invoicing.outbox_messages has no row
            await using (var cmd = rawConn.CreateCommand())
            {
                cmd.CommandText = "SELECT COUNT(*) FROM invoicing.outbox_messages WHERE payload::text LIKE @pattern;";
                cmd.Parameters.AddWithValue("@pattern", $"%{draftId}%");
                var count = Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
                Assert.Equal(0, count);
            }
        }

        // 3. Issue the same draft again through clean service: receives FAC-2026-000001 (no gap)
        await using (var spClean = BuildServiceProvider(tenantId))
        {
            var service = spClean.GetRequiredService<IIssueInvoiceService>();
            var res = await service.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, draftId));
            Assert.True(res.IsSuccess, res.Error);
            Assert.Equal("FAC-2026-000001", res.InvoiceNumber);
        }
    }

    [Fact]
    public async Task IssueInvoice_WithoutTenantProfile_ThrowsTenantSupplierProfileMissingExceptionAndConsumesNoNumber()
    {
        var tenantId = TenantId.New();
        Guid draftId;

        await using (var seedUow = new UnitOfWork(_fixture.ConnectionString))
        {
            await using var context = _fixture.CreateInvoicingContext(new SimpleTenantContext(tenantId), seedUow);
            var draft = Invoice.CreateDraft(tenantId, new DateOnly(2026, 4, 1), "1234567/A/A/M/000", new Customer("No Profile Client", "Tunis", "7654321/B/B/M/000"));
            draft.AddLine(new InvoiceLine(Guid.NewGuid(), "Line", 1m, 100m, 0.19m));
            context.Invoices.Add(draft);
            await context.SaveChangesAsync();
            draftId = draft.Id.Value;
        }

        await using (var sp = BuildServiceProvider(tenantId))
        {
            var issueService = sp.GetRequiredService<IIssueInvoiceService>();
            await Assert.ThrowsAsync<TenantSupplierProfileMissingException>(() =>
                issueService.IssueInvoiceAsync(new IssueInvoiceCommand(tenantId.Value, draftId)));
        }

        await using var rawConn = new NpgsqlConnection(_fixture.ConnectionString);
        await rawConn.OpenAsync();
        await using var cmd = rawConn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM invoicing.number_sequences WHERE tenant_id = @t;";
        cmd.Parameters.AddWithValue("@t", tenantId.Value);
        Assert.Equal(0L, Convert.ToInt64(await cmd.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture));
    }

    private sealed class FaultyAuditDecorator : IAuditLogWriter
    {
        private readonly IAuditLogWriter _inner;
        private readonly AuditDbContext _dbContext;

        public long AuditRowCountInsideTransaction = -1;

        public FaultyAuditDecorator(IAuditLogWriter inner, AuditDbContext dbContext)
        {
            _inner = inner;
            _dbContext = dbContext;
        }

        public async Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            await _inner.WriteAsync(entry, cancellationToken);

            AuditRowCountInsideTransaction = await _dbContext.AuditLogs
                .CountAsync(x => x.EntityId == entry.EntityId, cancellationToken);

            throw new InvalidOperationException("Injected audit writer failure after executing real writer.");
        }
    }

    private sealed class OutboxFailureSaveChangesInterceptor : SaveChangesInterceptor
    {
        public long ObservedOutboxRowCountInsideTransaction = -1;

        public override async ValueTask<int> SavedChangesAsync(
            SaveChangesCompletedEventData eventData,
            int result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context is InvoicingDbContext dbContext)
            {
                var outboxEntry = dbContext.ChangeTracker.Entries<OutboxMessage>().FirstOrDefault(e => e.Entity is not null);
                if (outboxEntry is not null)
                {
                    var conn = dbContext.Database.GetDbConnection();
                    await using var cmd = conn.CreateCommand();
                    cmd.Transaction = dbContext.Database.CurrentTransaction?.GetDbTransaction();
                    cmd.CommandText = "SELECT COUNT(*) FROM invoicing.outbox_messages WHERE id = @id;";
                    var p = cmd.CreateParameter();
                    p.ParameterName = "@id";
                    p.Value = outboxEntry.Entity.Id;
                    cmd.Parameters.Add(p);

                    ObservedOutboxRowCountInsideTransaction = Convert.ToInt64(
                        await cmd.ExecuteScalarAsync(cancellationToken),
                        System.Globalization.CultureInfo.InvariantCulture);

                    throw new InvalidOperationException("Injected outbox SaveChanges failure after insert executed.");
                }
            }

            return await base.SavedChangesAsync(eventData, result, cancellationToken);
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
