namespace TunisiaEInvoicing.Api.IntegrationTests;

using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Data.Common;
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
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Serilog;
using TunisiaEInvoicing.Api.Contracts.Invoices;
using TunisiaEInvoicing.Api.Endpoints;
using TunisiaEInvoicing.Api.Persistence;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Domain;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using TunisiaEInvoicing.Modules.Invoicing.Persistence;
using Xunit;

[Collection(ApiPostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class TenantProfileAndIdempotencyIntegrationTests
{
    private readonly ApiPostgresFixture _fixture;

    public TenantProfileAndIdempotencyIntegrationTests(ApiPostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed class FixedTenantContext(TenantId tenantId) : ITenantContext
    {
        public TenantId CurrentTenantId { get; } = tenantId;
    }

    private sealed class ControllableClock(DateTimeOffset utcNow) : ISystemClock
    {
        public DateTimeOffset UtcNow { get; set; } = utcNow;
    }

    private sealed class ClockTimeProvider(ISystemClock clock) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => clock.UtcNow;
    }

    private sealed class FaultInjectingAuditWriter(string targetAction) : IAuditLogWriter
    {
        public Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            if (string.Equals(entry.Action, targetAction, StringComparison.Ordinal))
            {
                throw new InvalidOperationException($"Injected post-insert failure on '{entry.Action}'.");
            }

            return Task.CompletedTask;
        }
    }

    private sealed class UnitOfWorkCounter
    {
        public int CommitCalls;
        public int RollbackCalls;

        public void Reset()
        {
            Interlocked.Exchange(ref CommitCalls, 0);
            Interlocked.Exchange(ref RollbackCalls, 0);
        }
    }

    private sealed class TrackingUnitOfWork(string connectionString, UnitOfWorkCounter counter) : IUnitOfWork
    {
        private readonly UnitOfWork _inner = new(connectionString);

        public DbConnection Connection => _inner.Connection;
        public IDbContextTransaction? CurrentTransaction => _inner.CurrentTransaction;

        public Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
            => _inner.BeginTransactionAsync(cancellationToken);

        public void Enlist(DbContext dbContext)
            => _inner.Enlist(dbContext);

        public async Task CommitAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref counter.CommitCalls);
            await _inner.CommitAsync(cancellationToken);
        }

        public async Task RollbackAsync(CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref counter.RollbackCalls);
            await _inner.RollbackAsync(cancellationToken);
        }

        public ValueTask DisposeAsync() => _inner.DisposeAsync();
        public void Dispose() => _inner.Dispose();
    }

    private WebApplicationFactory<Program> CreateApiFactory(
        ISystemClock? customClock = null,
        Action<IServiceCollection>? configureServices = null)
    {
        return _fixture.CreateApiFactory(builder =>
        {
            if (customClock is not null || configureServices is not null)
            {
                builder.ConfigureServices(services =>
                {
                    if (customClock is not null)
                    {
                        services.RemoveAll<ISystemClock>();
                        services.AddSingleton(customClock);
                        services.PostConfigure<Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerOptions>(
                            Microsoft.AspNetCore.Authentication.JwtBearer.JwtBearerDefaults.AuthenticationScheme,
                            options =>
                            {
                                options.TimeProvider = new ClockTimeProvider(customClock);
                                options.TokenValidationParameters.LifetimeValidator = (notBefore, expires, _, parameters) =>
                                {
                                    var now = customClock.UtcNow.UtcDateTime;
                                    var skew = parameters?.ClockSkew ?? TimeSpan.Zero;
                                    if (notBefore.HasValue && now + skew < notBefore.Value)
                                    {
                                        return false;
                                    }

                                    if (expires.HasValue && now - skew >= expires.Value)
                                    {
                                        return false;
                                    }

                                    return expires.HasValue;
                                };
                            });
                    }

                    configureServices?.Invoke(services);
                });
            }
        });
    }

    private async Task<(TenantId TenantId, string AdminEmail, string Password)> SeedAdminAsync(
        bool withProfile = false,
        string matriculeFiscal = "1234567/A/A/M/000")
    {
        var tenantId = TenantId.New();
        var hasher = new PasswordHasher<User>();
        const string password = "StrongPartB@Pass#2026!";
        var email = $"partb-admin-{Guid.NewGuid():N}@tenant.tn";

        await using var db = _fixture.CreateIdentityContext();
        db.Users.Add(new User(
            Guid.NewGuid(),
            tenantId,
            email,
            hasher.HashPassword(null!, password),
            UserRole.Admin,
            DateTimeOffset.UtcNow,
            isActive: true));
        await db.SaveChangesAsync();

        if (withProfile)
        {
            await using var invDb = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId));
            invDb.TenantProfiles.Add(new TenantProfile(
                tenantId,
                "Seeded Supplier Legal SARL",
                matriculeFiscal,
                "Tunis Centre",
                DateTimeOffset.UtcNow));
            await invDb.SaveChangesAsync();
        }

        return (tenantId, email, password);
    }

    private static async Task<string> LoginAsync(HttpClient client, string email, string password)
    {
        var resp = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, password));
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        var login = await resp.Content.ReadFromJsonAsync<LoginResponse>();
        Assert.NotNull(login);
        return login.AccessToken;
    }

    private static object DraftBody(
        string issueDate = "2026-05-10",
        string customerName = "Acme Customer SARL",
        decimal quantity = 2m,
        decimal unitPrice = 100m) => new
        {
            issueDate,
            customer = new
            {
                name = customerName,
                address = "10 Avenue Habib Bourguiba",
                matriculeFiscal = "7654321/B/B/M/000"
            },
            lines = new[]
            {
                new
                {
                    description = "Advisory",
                    quantity,
                    unitPriceExclTax = unitPrice,
                    vatRate = 0.19m
                }
            }
        };

    // =========================================================================
    // 1. Tenant Supplier Profile Tests
    // =========================================================================

    [Fact]
    public async Task TenantProfile_CrudLifecycle_Etag428And412_AuditWithoutPii_AndReplaceResnapshotsProfile()
    {
        var (tenantId, email, password) = await SeedAdminAsync(withProfile: false);
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        // 1. Absent profile -> GET returns 404 tenant.profile_not_found
        var missingGet = await client.GetAsync("/api/v1/tenant/profile");
        Assert.Equal(HttpStatusCode.NotFound, missingGet.StatusCode);
        using (var doc = JsonDocument.Parse(await missingGet.Content.ReadAsStringAsync()))
        {
            Assert.Equal("tenant.profile_not_found", doc.RootElement.GetProperty("code").GetString());
        }

        // 2. Draft create without profile -> 422 tenant.supplier_profile_missing
        var noProfileDraft = await client.PostAsJsonAsync("/api/v1/invoices", DraftBody());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, noProfileDraft.StatusCode);
        using (var doc = JsonDocument.Parse(await noProfileDraft.Content.ReadAsStringAsync()))
        {
            Assert.Equal("tenant.supplier_profile_missing", doc.RootElement.GetProperty("code").GetString());
        }

        // 3. Invalid matricule fiscal on PUT profile -> 422 invoice.invalid_matricule_fiscal
        var invalidMfPut = await client.PutAsJsonAsync("/api/v1/tenant/profile", new
        {
            legalName = "Alpha Legal SARL",
            matriculeFiscal = "INVALID-MF",
            address = "Tunis"
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, invalidMfPut.StatusCode);
        using (var doc = JsonDocument.Parse(await invalidMfPut.Content.ReadAsStringAsync()))
        {
            Assert.Equal("invoice.invalid_matricule_fiscal", doc.RootElement.GetProperty("code").GetString());
        }

        // 4. Create profile -> 201 Created + ETag + Location
        const string secretLegalName = "PII-Profile-Legal-Name-9911";
        const string secretAddress = "PII-Profile-Street-Address-8822";
        const string initialMf = "1234567/A/A/M/000";

        var createProfile = await client.PutAsJsonAsync("/api/v1/tenant/profile", new
        {
            legalName = secretLegalName,
            matriculeFiscal = initialMf,
            address = secretAddress
        });
        Assert.Equal(HttpStatusCode.Created, createProfile.StatusCode);
        Assert.Equal("/api/v1/tenant/profile", createProfile.Headers.Location?.ToString());
        var etag1 = createProfile.Headers.ETag!.ToString();
        var createdDto = await createProfile.Content.ReadFromJsonAsync<TenantProfileResponse>();
        Assert.Equal(tenantId.Value, createdDto!.TenantId);
        Assert.Equal(initialMf, createdDto.MatriculeFiscal);

        // 5. PUT when profile exists without If-Match -> 428; stale If-Match -> 412
        var missingIfMatch = await client.PutAsJsonAsync("/api/v1/tenant/profile", new
        {
            legalName = "New Name",
            matriculeFiscal = initialMf,
            address = "New Addr"
        });
        Assert.Equal(HttpStatusCode.PreconditionRequired, missingIfMatch.StatusCode);
        using (var doc = JsonDocument.Parse(await missingIfMatch.Content.ReadAsStringAsync()))
        {
            Assert.Equal("invoice.precondition_required", doc.RootElement.GetProperty("code").GetString());
        }

        using var staleReq = new HttpRequestMessage(HttpMethod.Put, "/api/v1/tenant/profile")
        {
            Content = JsonContent.Create(new { legalName = "New Name", matriculeFiscal = initialMf, address = "New Addr" })
        };
        staleReq.Headers.TryAddWithoutValidation("If-Match", "\"AAAAAQ\"");
        var staleResp = await client.SendAsync(staleReq);
        Assert.Equal(HttpStatusCode.PreconditionFailed, staleResp.StatusCode);

        // 6. Client-supplied supplierMatriculeFiscal on POST /invoices is rejected as unknown property (400)
        var bodyWithSupplier = await client.PostAsync(
            "/api/v1/invoices",
            new StringContent(
                "{\"issueDate\":\"2026-05-10\",\"supplierMatriculeFiscal\":\"9999999/A/A/M/000\",\"customer\":{\"name\":\"C\",\"address\":\"A\"},\"lines\":[{\"description\":\"X\",\"quantity\":1,\"unitPriceExclTax\":10,\"vatRate\":0.19}]}",
                Encoding.UTF8,
                "application/json"));
        Assert.Equal(HttpStatusCode.BadRequest, bodyWithSupplier.StatusCode);

        // 7. Create Draft -> snapshots MF from profile
        var draftResp = await client.PostAsJsonAsync("/api/v1/invoices", DraftBody());
        Assert.Equal(HttpStatusCode.Created, draftResp.StatusCode);
        var draftEtag = draftResp.Headers.ETag!.ToString();
        var draftDto = await draftResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal(initialMf, draftDto!.SupplierMatriculeFiscal);

        // 8. Before any issue, matriculeFiscal CAN change on PUT /api/v1/tenant/profile
        const string updatedMf = "9876543/B/B/M/000";
        using var updateProfileReq = new HttpRequestMessage(HttpMethod.Put, "/api/v1/tenant/profile")
        {
            Content = JsonContent.Create(new
            {
                legalName = secretLegalName + " v2",
                matriculeFiscal = updatedMf,
                address = secretAddress + " v2"
            })
        };
        updateProfileReq.Headers.TryAddWithoutValidation("If-Match", etag1);
        var updateProfileResp = await client.SendAsync(updateProfileReq);
        Assert.Equal(HttpStatusCode.OK, updateProfileResp.StatusCode);
        Assert.NotEqual(etag1, updateProfileResp.Headers.ETag!.ToString());

        // 9. Replace Draft -> re-snapshots updated MF from tenant profile
        using var replaceDraftReq = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/invoices/{draftDto.Id}")
        {
            Content = JsonContent.Create(DraftBody(customerName: "Re-snapshotted Client"))
        };
        replaceDraftReq.Headers.TryAddWithoutValidation("If-Match", draftEtag);
        var replacedResp = await client.SendAsync(replaceDraftReq);
        Assert.Equal(HttpStatusCode.OK, replacedResp.StatusCode);
        var replacedDto = await replacedResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal(updatedMf, replacedDto!.SupplierMatriculeFiscal);

        // 10. Audit entries for TenantProfileCreated / TenantProfileUpdated exclude legalName, address, matriculeFiscal
        var auditPage = await client.GetFromJsonAsync<PagedResponse<AuditLogItemResponse>>("/api/v1/audit?entityType=TenantProfile&pageSize=20");
        Assert.Equal(2, auditPage!.Total);
        Assert.Contains(auditPage.Items, a => a.Action == "TenantProfileCreated");
        Assert.Contains(auditPage.Items, a => a.Action == "TenantProfileUpdated");
        foreach (var entry in auditPage.Items)
        {
            Assert.DoesNotContain(secretLegalName, entry.Details ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(secretAddress, entry.Details ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(initialMf, entry.Details ?? string.Empty, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(updatedMf, entry.Details ?? string.Empty, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public async Task TenantProfile_MatriculeLockedAfterIssuedDocument_Returns409_WhileNameAndAddressRemainEditable()
    {
        var (_, email, password) = await SeedAdminAsync(withProfile: true, matriculeFiscal: "1234567/A/A/M/000");
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        // Create and issue one invoice
        var draft = await (await client.PostAsJsonAsync("/api/v1/invoices", DraftBody())).Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        var issueResp = await client.PostAsync($"/api/v1/invoices/{draft!.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, issueResp.StatusCode);

        var profileGet = await client.GetAsync("/api/v1/tenant/profile");
        var profileEtag = profileGet.Headers.ETag!.ToString();

        // Attempt to change matricule_fiscal after issue -> 409 tenant.matricule_locked
        using var lockedReq = new HttpRequestMessage(HttpMethod.Put, "/api/v1/tenant/profile")
        {
            Content = JsonContent.Create(new
            {
                legalName = "Renamed After Issue",
                matriculeFiscal = "9876543/B/B/M/000",
                address = "New Address"
            })
        };
        lockedReq.Headers.TryAddWithoutValidation("If-Match", profileEtag);
        var lockedResp = await client.SendAsync(lockedReq);
        Assert.Equal(HttpStatusCode.Conflict, lockedResp.StatusCode);
        using (var doc = JsonDocument.Parse(await lockedResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("tenant.matricule_locked", doc.RootElement.GetProperty("code").GetString());
        }

        // Changing legalName and address with same matricule_fiscal -> 200 OK; issued invoice retains stored MF
        using var nameUpdateReq = new HttpRequestMessage(HttpMethod.Put, "/api/v1/tenant/profile")
        {
            Content = JsonContent.Create(new
            {
                legalName = "Renamed Legal Name Kept MF",
                matriculeFiscal = "1234567/A/A/M/000",
                address = "Updated Street Tunis"
            })
        };
        nameUpdateReq.Headers.TryAddWithoutValidation("If-Match", profileEtag);
        var okResp = await client.SendAsync(nameUpdateReq);
        Assert.Equal(HttpStatusCode.OK, okResp.StatusCode);

        var issuedAfter = await client.GetFromJsonAsync<InvoiceDetailResponse>($"/api/v1/invoices/{draft.Id}");
        Assert.Equal("1234567/A/A/M/000", issuedAfter!.SupplierMatriculeFiscal);
        Assert.Equal("Seeded Supplier Legal SARL", issuedAfter.SupplierLegalName);
        Assert.Equal("Tunis Centre", issuedAfter.SupplierAddress);

        // New drafts created after the profile name/address update carry the updated name/address while matricule remains unchanged
        var secondDraft = await (await client.PostAsJsonAsync("/api/v1/invoices", DraftBody(customerName: "After Rename Client")))
            .Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal("1234567/A/A/M/000", secondDraft!.SupplierMatriculeFiscal);
        Assert.Equal("Renamed Legal Name Kept MF", secondDraft.SupplierLegalName);
        Assert.Equal("Updated Street Tunis", secondDraft.SupplierAddress);
    }

    [Fact]
    public async Task TenantProfile_DevSeeding_CreatesDefaultProfileOnceIdempotentlyInDevelopmentOnly()
    {
        const string devSeedPassword = "PartBDevSeedPassword#2026!";

        await using (var cleanIdDb = _fixture.CreateIdentityContext())
        {
            var existingUsers = await cleanIdDb.Users.IgnoreQueryFilters()
                .Where(u => u.TenantId == DevTenantContext.DefaultTenantId)
                .ToListAsync();
            cleanIdDb.Users.RemoveRange(existingUsers);
            await cleanIdDb.SaveChangesAsync();
        }

        await using (var cleanInvDb = _fixture.CreateInvoicingContext(new FixedTenantContext(DevTenantContext.DefaultTenantId)))
        {
            var existingProfiles = await cleanInvDb.TenantProfiles.ToListAsync();
            cleanInvDb.TenantProfiles.RemoveRange(existingProfiles);
            await cleanInvDb.SaveChangesAsync();
        }

        // 1. Seed via owner '--migrate --respect-apply-flag' CLI
        var devMigConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Migrations"] = _fixture.AdminConnectionString,
                ["APPLY_MIGRATIONS"] = "true",
                ["SEED_DEV_USERS"] = "true",
                ["DEV_SEED_PASSWORD"] = devSeedPassword,
                ["RUNTIME_DB_USER"] = ApiPostgresFixture.RuntimeRoleName,
                ["RUNTIME_DB_PASSWORD"] = _fixture.RuntimePassword
            })
            .Build();
        await using (var migLogger = new LoggerConfiguration().CreateLogger())
        {
            Assert.Equal(0, await DatabaseMigrationCli.RunAsync(
                devMigConfig,
                new SimpleCliHostEnv(Environments.Development),
                respectApplyFlag: true,
                migLogger));
        }

        using var factory1 = _fixture.CreateApiFactory(builder =>
        {
            builder.UseEnvironment("Development");
        });

        var client = factory1.CreateClient();
        var token = await LoginAsync(client, "admin@tunisia-einvoicing.local", devSeedPassword);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var profileResp = await client.GetAsync("/api/v1/tenant/profile");
        Assert.Equal(HttpStatusCode.OK, profileResp.StatusCode);
        var profile = await profileResp.Content.ReadFromJsonAsync<TenantProfileResponse>();
        Assert.Equal(DevTenantContext.DefaultTenantId.Value, profile!.TenantId);

        // Second CLI migration run with SEED_DEV_USERS=true stays idempotent (still 1 row)
        await using (var migLogger2 = new LoggerConfiguration().CreateLogger())
        {
            Assert.Equal(0, await DatabaseMigrationCli.RunAsync(
                devMigConfig,
                new SimpleCliHostEnv(Environments.Development),
                respectApplyFlag: true,
                migLogger2));
        }

        await using var verifyDb = _fixture.CreateInvoicingContext(new FixedTenantContext(DevTenantContext.DefaultTenantId));
        var count = await verifyDb.TenantProfiles.CountAsync(p => p.TenantId == DevTenantContext.DefaultTenantId);
        Assert.Equal(1, count);

        // Production never seeds a profile
        using var rsa = RSA.Create(2048);
        var pem = rsa.ExportRSAPrivateKeyPem();
        var cleanTenant = TenantId.New();
        using var prodFactory = _fixture.CreateApiFactory(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("SEED_DEV_USERS", "true");
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", pem);
        });
        using var scope = prodFactory.Services.CreateScope();
        foreach (var seeder in scope.ServiceProvider.GetServices<IDevDataSeeder>())
        {
            await seeder.SeedAsync();
        }
        await using var prodCheckDb = _fixture.CreateInvoicingContext(new FixedTenantContext(cleanTenant));
        Assert.Empty(await prodCheckDb.TenantProfiles.ToListAsync());
    }

    private sealed class SimpleCliHostEnv(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "TunisiaEInvoicing.Api.IntegrationTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    // =========================================================================
    // 2. Issue-Date Validation With Fake ISystemClock
    // =========================================================================

    [Fact]
    public async Task IssueDate_WithFakeClock_AcceptsTodayAndTodayPlus1_RejectsTodayPlus2OnCreateReplaceAndCreditNote()
    {
        var fakeClock = new ControllableClock(new DateTimeOffset(2026, 5, 10, 22, 30, 0, TimeSpan.Zero));
        var (_, email, password) = await SeedAdminAsync(withProfile: true);
        using var factory = CreateApiFactory(customClock: fakeClock);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        // 1. Create: today (2026-05-10) accepted, today+1 (2026-05-11) accepted, today+2 (2026-05-12) -> 422 invoice.issue_date_in_future
        var todayCreate = await client.PostAsJsonAsync("/api/v1/invoices", DraftBody("2026-05-10"));
        Assert.Equal(HttpStatusCode.Created, todayCreate.StatusCode);

        var plusOneCreate = await client.PostAsJsonAsync("/api/v1/invoices", DraftBody("2026-05-11"));
        Assert.Equal(HttpStatusCode.Created, plusOneCreate.StatusCode);
        var plusOneEtag = plusOneCreate.Headers.ETag!.ToString();
        var plusOneDto = await plusOneCreate.Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        var plusTwoCreate = await client.PostAsJsonAsync("/api/v1/invoices", DraftBody("2026-05-12"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, plusTwoCreate.StatusCode);
        using (var doc = JsonDocument.Parse(await plusTwoCreate.Content.ReadAsStringAsync()))
        {
            Assert.Equal("invoice.issue_date_in_future", doc.RootElement.GetProperty("code").GetString());
        }

        // 2. Replace draft: today+1 accepted, today+2 rejected 422
        using var replaceOk = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/invoices/{plusOneDto!.Id}")
        {
            Content = JsonContent.Create(DraftBody("2026-05-11", customerName: "Today+1 Replace"))
        };
        replaceOk.Headers.TryAddWithoutValidation("If-Match", plusOneEtag);
        var replaceOkResp = await client.SendAsync(replaceOk);
        Assert.Equal(HttpStatusCode.OK, replaceOkResp.StatusCode);
        var etagAfterReplace = replaceOkResp.Headers.ETag!.ToString();

        using var replaceBad = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/invoices/{plusOneDto.Id}")
        {
            Content = JsonContent.Create(DraftBody("2026-05-12", customerName: "Future Replace"))
        };
        replaceBad.Headers.TryAddWithoutValidation("If-Match", etagAfterReplace);
        var replaceBadResp = await client.SendAsync(replaceBad);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, replaceBadResp.StatusCode);
        using (var doc = JsonDocument.Parse(await replaceBadResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("invoice.issue_date_in_future", doc.RootElement.GetProperty("code").GetString());
        }

        // 3. Issue and credit-note create: today+1 accepted, today+2 rejected 422
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/v1/invoices/{plusOneDto.Id}/issue", null)).StatusCode);

        var cnOk = await client.PostAsJsonAsync($"/api/v1/invoices/{plusOneDto.Id}/credit-notes", new
        {
            issueDate = "2026-05-11",
            lines = new[] { new { description = "Refund", quantity = 1m, unitPriceExclTax = 10m, vatRate = 0.19m } }
        });
        Assert.Equal(HttpStatusCode.Created, cnOk.StatusCode);

        var cnBad = await client.PostAsJsonAsync($"/api/v1/invoices/{plusOneDto.Id}/credit-notes", new
        {
            issueDate = "2026-05-12",
            lines = new[] { new { description = "Refund", quantity = 1m, unitPriceExclTax = 10m, vatRate = 0.19m } }
        });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, cnBad.StatusCode);
        using (var doc = JsonDocument.Parse(await cnBad.Content.ReadAsStringAsync()))
        {
            Assert.Equal("invoice.issue_date_in_future", doc.RootElement.GetProperty("code").GetString());
        }
    }

    // =========================================================================
    // 3. Idempotency Keys Tests
    // =========================================================================

    [Fact]
    public async Task Idempotency_ReplayReturnsSameIdCurrentStateETagAndReplayedHeader_CreatesOneRow()
    {
        var (tenantId, email, password) = await SeedAdminAsync(withProfile: true);
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        const string idemKey = "idem-replay-invoice-key-0001";
        var body = DraftBody();

        using var req1 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices") { Content = JsonContent.Create(body) };
        req1.Headers.TryAddWithoutValidation("Idempotency-Key", idemKey);
        var resp1 = await client.SendAsync(req1);
        Assert.Equal(HttpStatusCode.Created, resp1.StatusCode);
        Assert.False(resp1.Headers.Contains("Idempotent-Replayed"));
        var dto1 = await resp1.Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        // Issue invoice so its state and ETag change
        var issueResp = await client.PostAsync($"/api/v1/invoices/{dto1!.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, issueResp.StatusCode);
        var issuedEtag = issueResp.Headers.ETag!.ToString();

        // Replay returns stored 201 + Location, header Idempotent-Replayed: true, AND CURRENT Issued state + CURRENT ETag
        using var req2 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices") { Content = JsonContent.Create(body) };
        req2.Headers.TryAddWithoutValidation("Idempotency-Key", idemKey);
        var resp2 = await client.SendAsync(req2);
        Assert.Equal(HttpStatusCode.Created, resp2.StatusCode);
        Assert.Equal(resp1.Headers.Location?.ToString(), resp2.Headers.Location?.ToString());
        Assert.Equal(issuedEtag, resp2.Headers.ETag!.ToString());
        Assert.True(resp2.Headers.TryGetValues("Idempotent-Replayed", out var replayedValues));
        Assert.Equal("true", replayedValues.Single());

        var dto2 = await resp2.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal(dto1.Id, dto2!.Id);
        Assert.Equal("Issued", dto2.Status);

        await using var db = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId));
        Assert.Equal(1, await db.Invoices.CountAsync());
        Assert.Equal(1, await db.IdempotencyKeys.CountAsync());
    }

    [Fact]
    public async Task Idempotency_TenParallelRequestsWithSameKey_CreateExactlyOneInvoice()
    {
        var (tenantId, email, password) = await SeedAdminAsync(withProfile: true);
        using var factory = CreateApiFactory();
        var setupClient = factory.CreateClient();
        var token = await LoginAsync(setupClient, email, password);

        const string idemKey = "idem-parallel-ten-requests-01";
        var body = DraftBody(customerName: "Parallel Winner");

        var tasks = Enumerable.Range(0, 10).Select(async _ =>
        {
            var c = factory.CreateClient();
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices")
            {
                Content = JsonContent.Create(body)
            };
            req.Headers.TryAddWithoutValidation("Idempotency-Key", idemKey);
            var resp = await c.SendAsync(req);
            Assert.Equal(HttpStatusCode.Created, resp.StatusCode);
            var dto = await resp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
            var isReplayed = resp.Headers.TryGetValues("Idempotent-Replayed", out var vals)
                && vals.Contains("true", StringComparer.OrdinalIgnoreCase);
            return (Id: dto!.Id, IsReplayed: isReplayed);
        });

        var results = await Task.WhenAll(tasks);

        Assert.Single(results, r => !r.IsReplayed);
        Assert.Equal(9, results.Count(r => r.IsReplayed));
        Assert.Single(results.Select(r => r.Id).Distinct());

        await using var db = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId));
        Assert.Equal(1, await db.Invoices.CountAsync());
        Assert.Equal(1, await db.IdempotencyKeys.CountAsync());
    }

    [Fact]
    public async Task Idempotency_DifferentBodyOrDifferentRouteWithSameKey_Returns422KeyReuseMismatch()
    {
        var (_, email, password) = await SeedAdminAsync(withProfile: true);
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        const string idemKey = "idem-mismatch-reuse-key-0001";

        using var req1 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices")
        {
            Content = JsonContent.Create(DraftBody(unitPrice: 100m))
        };
        req1.Headers.TryAddWithoutValidation("Idempotency-Key", idemKey);
        var resp1 = await client.SendAsync(req1);
        Assert.Equal(HttpStatusCode.Created, resp1.StatusCode);
        var created = await resp1.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/v1/invoices/{created!.Id}/issue", null)).StatusCode);

        // Different body on same route -> 422 idempotency.key_reuse_mismatch
        using var diffBodyReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices")
        {
            Content = JsonContent.Create(DraftBody(unitPrice: 250m))
        };
        diffBodyReq.Headers.TryAddWithoutValidation("Idempotency-Key", idemKey);
        var diffBodyResp = await client.SendAsync(diffBodyReq);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, diffBodyResp.StatusCode);
        using (var doc = JsonDocument.Parse(await diffBodyResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("idempotency.key_reuse_mismatch", doc.RootElement.GetProperty("code").GetString());
        }

        // Same key reused on credit-notes route -> 422 idempotency.key_reuse_mismatch
        using var diffRouteReq = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/invoices/{created.Id}/credit-notes")
        {
            Content = JsonContent.Create(new
            {
                issueDate = "2026-05-10",
                lines = new[] { new { description = "Refund", quantity = 1m, unitPriceExclTax = 10m, vatRate = 0.19m } }
            })
        };
        diffRouteReq.Headers.TryAddWithoutValidation("Idempotency-Key", idemKey);
        var diffRouteResp = await client.SendAsync(diffRouteReq);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, diffRouteResp.StatusCode);
        using (var doc = JsonDocument.Parse(await diffRouteResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("idempotency.key_reuse_mismatch", doc.RootElement.GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task Idempotency_CreditNoteCreate_ReplaysSameIdAndMismatchReturns422()
    {
        var (tenantId, email, password) = await SeedAdminAsync(withProfile: true);
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        var orig = await (await client.PostAsJsonAsync("/api/v1/invoices", DraftBody())).Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsync($"/api/v1/invoices/{orig!.Id}/issue", null)).StatusCode);

        const string cnKey = "idem-credit-note-replay-0001";
        var cnPayload = new
        {
            issueDate = "2026-05-11",
            lines = new[] { new { description = "Refund", quantity = 1m, unitPriceExclTax = 25m, vatRate = 0.19m } }
        };

        using var req1 = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/invoices/{orig.Id}/credit-notes") { Content = JsonContent.Create(cnPayload) };
        req1.Headers.TryAddWithoutValidation("Idempotency-Key", cnKey);
        var r1 = await client.SendAsync(req1);
        Assert.Equal(HttpStatusCode.Created, r1.StatusCode);
        var cn1 = await r1.Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        using var req2 = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/invoices/{orig.Id}/credit-notes") { Content = JsonContent.Create(cnPayload) };
        req2.Headers.TryAddWithoutValidation("Idempotency-Key", cnKey);
        var r2 = await client.SendAsync(req2);
        Assert.Equal(HttpStatusCode.Created, r2.StatusCode);
        Assert.True(r2.Headers.TryGetValues("Idempotent-Replayed", out var replayed) && replayed.Single() == "true");
        var cn2 = await r2.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal(cn1!.Id, cn2!.Id);

        using var reqMismatch = new HttpRequestMessage(HttpMethod.Post, $"/api/v1/invoices/{orig.Id}/credit-notes")
        {
            Content = JsonContent.Create(new
            {
                issueDate = "2026-05-11",
                lines = new[] { new { description = "Different Refund", quantity = 1m, unitPriceExclTax = 30m, vatRate = 0.19m } }
            })
        };
        reqMismatch.Headers.TryAddWithoutValidation("Idempotency-Key", cnKey);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.SendAsync(reqMismatch)).StatusCode);

        await using var db = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId));
        Assert.Equal(2, await db.Invoices.CountAsync()); // original + 1 credit note
    }

    [Fact]
    public async Task Idempotency_CrossTenantKeyIndependence_AllowsIdenticalKeyPerTenant()
    {
        var (tenantA, emailA, passA) = await SeedAdminAsync(withProfile: true, matriculeFiscal: "1234567/A/A/M/000");
        var (tenantB, emailB, passB) = await SeedAdminAsync(withProfile: true, matriculeFiscal: "7654321/B/B/M/000");
        using var factory = CreateApiFactory();
        var clientA = factory.CreateClient();
        var clientB = factory.CreateClient();

        clientA.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientA, emailA, passA));
        clientB.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(clientB, emailB, passB));

        const string sharedKey = "shared-cross-tenant-key-0001";

        using var reqA = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices") { Content = JsonContent.Create(DraftBody(customerName: "Client A")) };
        reqA.Headers.TryAddWithoutValidation("Idempotency-Key", sharedKey);
        var respA = await clientA.SendAsync(reqA);
        Assert.Equal(HttpStatusCode.Created, respA.StatusCode);
        Assert.False(respA.Headers.Contains("Idempotent-Replayed"));
        var invA = await respA.Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        using var reqB = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices") { Content = JsonContent.Create(DraftBody(customerName: "Client B", unitPrice: 999m)) };
        reqB.Headers.TryAddWithoutValidation("Idempotency-Key", sharedKey);
        var respB = await clientB.SendAsync(reqB);
        Assert.Equal(HttpStatusCode.Created, respB.StatusCode);
        Assert.False(respB.Headers.Contains("Idempotent-Replayed"));
        var invB = await respB.Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        Assert.NotEqual(invA!.Id, invB!.Id);
        Assert.Equal("Client B", invB.Customer.Name);

        await using var dbA = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantA));
        Assert.Single(await dbA.IdempotencyKeys.ToListAsync());
        await using var dbB = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantB));
        Assert.Single(await dbB.IdempotencyKeys.ToListAsync());
    }

    [Fact]
    public async Task Idempotency_InvalidFormatReturns400_AndMissingKeyCreatesDistinctDrafts()
    {
        var (tenantId, email, password) = await SeedAdminAsync(withProfile: true);
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        foreach (var badKey in new[] { "   ", "too-short", "invalid space key 1234", new string('a', 65) })
        {
            using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices") { Content = JsonContent.Create(DraftBody()) };
            req.Headers.TryAddWithoutValidation("Idempotency-Key", badKey);
            var resp = await client.SendAsync(req);
            Assert.Equal(HttpStatusCode.BadRequest, resp.StatusCode);
            using var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync());
            Assert.Equal("request.invalid_idempotency_key", doc.RootElement.GetProperty("code").GetString());
        }

        // Absent key -> each request creates a new distinct invoice
        var first = await (await client.PostAsJsonAsync("/api/v1/invoices", DraftBody())).Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        var second = await (await client.PostAsJsonAsync("/api/v1/invoices", DraftBody())).Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.NotEqual(first!.Id, second!.Id);

        await using var db = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId));
        Assert.Equal(2, await db.Invoices.CountAsync());
        Assert.Equal(0, await db.IdempotencyKeys.CountAsync());
    }

    [Fact]
    public async Task Idempotency_ExpiredKeyIsTreatedAsAbsentAndCanBeReused()
    {
        var clock = new ControllableClock(new DateTimeOffset(2026, 5, 10, 10, 0, 0, TimeSpan.Zero));
        var (tenantId, email, password) = await SeedAdminAsync(withProfile: true);
        using var factory = CreateApiFactory(customClock: clock);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        const string key = "idem-expired-reuse-key-0001";

        using var req1 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices") { Content = JsonContent.Create(DraftBody(unitPrice: 100m)) };
        req1.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        var r1 = await client.SendAsync(req1);
        Assert.Equal(HttpStatusCode.Created, r1.StatusCode);
        var dto1 = await r1.Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        // Advance clock past 24 hours expiration and re-authenticate with a token valid at the new clock time
        clock.UtcNow = clock.UtcNow.AddHours(24).AddMinutes(1);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        // Reuse expired key even with a different body -> succeeds and creates a second invoice
        using var req2 = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices") { Content = JsonContent.Create(DraftBody(unitPrice: 200m)) };
        req2.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        var r2 = await client.SendAsync(req2);
        Assert.Equal(HttpStatusCode.Created, r2.StatusCode);
        Assert.False(r2.Headers.Contains("Idempotent-Replayed"));
        var dto2 = await r2.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.NotEqual(dto1!.Id, dto2!.Id);

        await using var db = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId));
        Assert.Equal(2, await db.Invoices.CountAsync());
        var storedKey = await db.IdempotencyKeys.SingleAsync();
        Assert.Equal(dto2.Id, storedKey.ResourceId);
    }

    [Fact]
    public async Task Idempotency_FailureAfterKeyInsert_RollsBackKeyAndInvoice()
    {
        var (tenantId, email, password) = await SeedAdminAsync(withProfile: true);
        const string key = "idem-failure-rollback-key01";

        // Failure injection inside transaction right after idempotency_keys + invoices INSERT SaveChangesAsync
        using (var failingFactory = CreateApiFactory(configureServices: services =>
        {
            services.RemoveAll<IAuditLogWriter>();
            services.AddScoped<IAuditLogWriter>(_ => new FaultInjectingAuditWriter("DraftCreated"));
        }))
        {
            var client = failingFactory.CreateClient();
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

            using var failReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices") { Content = JsonContent.Create(DraftBody()) };
            failReq.Headers.TryAddWithoutValidation("Idempotency-Key", key);
            var failResp = await client.SendAsync(failReq);
            Assert.Equal(HttpStatusCode.InternalServerError, failResp.StatusCode);
        }

        // Neither idempotency_keys nor invoices committed
        await using (var db = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId)))
        {
            Assert.Equal(0, await db.IdempotencyKeys.CountAsync());
            Assert.Equal(0, await db.Invoices.CountAsync());
        }

        // Subsequent retry with same key in healthy factory succeeds cleanly
        using var healthyFactory = CreateApiFactory();
        var healthyClient = healthyFactory.CreateClient();
        healthyClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(healthyClient, email, password));

        using var retryReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices") { Content = JsonContent.Create(DraftBody()) };
        retryReq.Headers.TryAddWithoutValidation("Idempotency-Key", key);
        var retryResp = await healthyClient.SendAsync(retryReq);
        Assert.Equal(HttpStatusCode.Created, retryResp.StatusCode);
        Assert.False(retryResp.Headers.Contains("Idempotent-Replayed"));
    }

    // =========================================================================
    // 4. Phase 5 Part B Review Fixes: Issue-Time Re-Snapshot, Locks, & Races
    // =========================================================================

    [Fact]
    public async Task Issue_NonCreditNoteDraftAfterProfileUpdate_ResnapshotsMatriculeNameAddressOntoInvoiceAndCreditNote()
    {
        var (tenantId, email, password) = await SeedAdminAsync(withProfile: true, matriculeFiscal: "1234567/A/A/M/000");
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        // 1. Create draft with initial profile (MF1, Seeded Supplier Legal SARL, Tunis Centre)
        var draftResp = await client.PostAsJsonAsync("/api/v1/invoices", DraftBody());
        Assert.Equal(HttpStatusCode.Created, draftResp.StatusCode);
        var draftDto = await draftResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal("1234567/A/A/M/000", draftDto!.SupplierMatriculeFiscal);
        Assert.Equal("Seeded Supplier Legal SARL", draftDto.SupplierLegalName);
        Assert.Equal("Tunis Centre", draftDto.SupplierAddress);

        // 2. Before any document is issued, update profile matricule, legalName, and address
        const string newMf = "9876543/B/B/M/000";
        const string newName = "Re-Snapshotted Supplier SARL";
        const string newAddress = "42 Avenue Mohamed V, Sousse";

        var profileEtag = (await client.GetAsync("/api/v1/tenant/profile")).Headers.ETag!.ToString();
        using var putProfile = new HttpRequestMessage(HttpMethod.Put, "/api/v1/tenant/profile")
        {
            Content = JsonContent.Create(new { legalName = newName, matriculeFiscal = newMf, address = newAddress })
        };
        putProfile.Headers.TryAddWithoutValidation("If-Match", profileEtag);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(putProfile)).StatusCode);

        // 3. Issue draft WITHOUT calling PUT /api/v1/invoices/{id} first -> issue transaction must re-snapshot
        var issueResp = await client.PostAsync($"/api/v1/invoices/{draftDto.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, issueResp.StatusCode);
        var issuedDto = await issueResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        Assert.Equal(newMf, issuedDto!.SupplierMatriculeFiscal);
        Assert.Equal(newName, issuedDto.SupplierLegalName);
        Assert.Equal(newAddress, issuedDto.SupplierAddress);

        await using (var db = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId)))
        {
            var persisted = await db.Invoices.Include(i => i.Lines).SingleAsync(i => i.Id == new Modules.Invoicing.InvoiceId(draftDto.Id));
            Assert.Equal(newMf, persisted.SupplierMatriculeFiscal);
            Assert.Equal(newName, persisted.SupplierLegalName);
            Assert.Equal(newAddress, persisted.SupplierAddress);
            Assert.True(persisted.VerifyContentHash());
        }

        // 4. Everything derived from the issued invoice (e.g. linked credit note) carries the new supplier identity
        var cnResp = await client.PostAsJsonAsync($"/api/v1/invoices/{issuedDto.Id}/credit-notes", new
        {
            issueDate = "2026-05-12",
            lines = new[] { new { description = "Refund", quantity = 1m, unitPriceExclTax = 50m, vatRate = 0.19m } }
        });
        Assert.Equal(HttpStatusCode.Created, cnResp.StatusCode);
        var cnDto = await cnResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal(newMf, cnDto!.SupplierMatriculeFiscal);
        Assert.Equal(newName, cnDto.SupplierLegalName);
        Assert.Equal(newAddress, cnDto.SupplierAddress);

        var cnIssueResp = await client.PostAsync($"/api/v1/invoices/{cnDto.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, cnIssueResp.StatusCode);
        var cnIssued = await cnIssueResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal(newMf, cnIssued!.SupplierMatriculeFiscal);
        Assert.Equal(newName, cnIssued.SupplierLegalName);
        Assert.Equal(newAddress, cnIssued.SupplierAddress);
    }

    [Fact]
    public async Task CreditNote_IssuedAfterProfileNameAndAddressChange_RetainsOriginalInvoiceSupplier()
    {
        var (_, email, password) = await SeedAdminAsync(withProfile: true, matriculeFiscal: "1234567/A/A/M/000");
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        // 1. Create and issue original invoice under initial profile ("Seeded Supplier Legal SARL", "Tunis Centre")
        var origDraft = await (await client.PostAsJsonAsync("/api/v1/invoices", DraftBody())).Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        var origIssued = await (await client.PostAsync($"/api/v1/invoices/{origDraft!.Id}/issue", null)).Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal("Seeded Supplier Legal SARL", origIssued!.SupplierLegalName);
        Assert.Equal("Tunis Centre", origIssued.SupplierAddress);

        // 2. Update profile legalName/address -> create credit note draft -> update profile legalName/address again -> issue credit note
        var etag1 = (await client.GetAsync("/api/v1/tenant/profile")).Headers.ETag!.ToString();
        using var put1 = new HttpRequestMessage(HttpMethod.Put, "/api/v1/tenant/profile")
        {
            Content = JsonContent.Create(new { legalName = "Profile Renamed Before CN Draft", matriculeFiscal = "1234567/A/A/M/000", address = "Addr 2" })
        };
        put1.Headers.TryAddWithoutValidation("If-Match", etag1);
        var put1Resp = await client.SendAsync(put1);
        Assert.Equal(HttpStatusCode.OK, put1Resp.StatusCode);
        var etag2 = put1Resp.Headers.ETag!.ToString();

        var cnDraftResp = await client.PostAsJsonAsync($"/api/v1/invoices/{origIssued.Id}/credit-notes", new
        {
            issueDate = "2026-05-12",
            lines = new[] { new { description = "Partial refund", quantity = 1m, unitPriceExclTax = 50m, vatRate = 0.19m } }
        });
        Assert.Equal(HttpStatusCode.Created, cnDraftResp.StatusCode);
        var cnDraft = await cnDraftResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        using var put2 = new HttpRequestMessage(HttpMethod.Put, "/api/v1/tenant/profile")
        {
            Content = JsonContent.Create(new { legalName = "Profile Renamed Before CN Issue", matriculeFiscal = "1234567/A/A/M/000", address = "Addr 3" })
        };
        put2.Headers.TryAddWithoutValidation("If-Match", etag2);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(put2)).StatusCode);

        var cnIssueResp = await client.PostAsync($"/api/v1/invoices/{cnDraft!.Id}/issue", null);
        Assert.Equal(HttpStatusCode.OK, cnIssueResp.StatusCode);
        var cnIssued = await cnIssueResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        Assert.Equal("1234567/A/A/M/000", cnIssued!.SupplierMatriculeFiscal);
        Assert.Equal("Seeded Supplier Legal SARL", cnIssued.SupplierLegalName);
        Assert.Equal("Tunis Centre", cnIssued.SupplierAddress);
    }

    [Fact]
    public async Task Issue_WhenTenantProfileRemoved_Returns422SupplierProfileMissing()
    {
        var (tenantId, email, password) = await SeedAdminAsync(withProfile: true, matriculeFiscal: "1234567/A/A/M/000");
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        var draft = await (await client.PostAsJsonAsync("/api/v1/invoices", DraftBody())).Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        await using (var db = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId)))
        {
            await db.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM invoicing.tenant_profiles WHERE tenant_id = {tenantId.Value}");
        }

        var issueResp = await client.PostAsync($"/api/v1/invoices/{draft!.Id}/issue", null);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, issueResp.StatusCode);
        using (var doc = JsonDocument.Parse(await issueResp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("tenant.supplier_profile_missing", doc.RootElement.GetProperty("code").GetString());
        }

        await using var rawConn = new NpgsqlConnection(_fixture.ConnectionString);
        await rawConn.OpenAsync();
        await using var cmd = rawConn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM invoicing.number_sequences WHERE tenant_id = @t;";
        cmd.Parameters.AddWithValue("@t", tenantId.Value);
        Assert.Equal(0L, Convert.ToInt64(await cmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
    }

    [Fact]
    public async Task Issue_ConcurrentWithProfileMatriculeUpdate_NeverProducesMismatchedIssuedInvoice()
    {
        const string mfOld = "1234567/A/A/M/000";
        const string mfNew = "9876543/B/B/M/000";

        for (var iteration = 0; iteration < 4; iteration++)
        {
            var (_, email, password) = await SeedAdminAsync(withProfile: true, matriculeFiscal: mfOld);
            using var factory = CreateApiFactory();
            var jwt = await LoginAsync(factory.CreateClient(), email, password);

            var setupClient = factory.CreateClient();
            setupClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            var draft = await (await setupClient.PostAsJsonAsync("/api/v1/invoices", DraftBody())).Content.ReadFromJsonAsync<InvoiceDetailResponse>();
            var profileEtag = (await setupClient.GetAsync("/api/v1/tenant/profile")).Headers.ETag!.ToString();

            var issueClient = factory.CreateClient();
            issueClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            var putClient = factory.CreateClient();
            putClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

            var issueTask = issueClient.PostAsync($"/api/v1/invoices/{draft!.Id}/issue", null);
            var putTask = Task.Run(async () =>
            {
                using var req = new HttpRequestMessage(HttpMethod.Put, "/api/v1/tenant/profile")
                {
                    Content = JsonContent.Create(new
                    {
                        legalName = "Raced New Legal SARL",
                        matriculeFiscal = mfNew,
                        address = "Raced New Address"
                    })
                };
                req.Headers.TryAddWithoutValidation("If-Match", profileEtag);
                return await putClient.SendAsync(req);
            });

            await Task.WhenAll(issueTask, putTask);
            var issueResp = await issueTask;
            var putResp = await putTask;

            Assert.Equal(HttpStatusCode.OK, issueResp.StatusCode);
            Assert.True(
                putResp.StatusCode == HttpStatusCode.OK || putResp.StatusCode == HttpStatusCode.Conflict,
                $"Expected PUT to succeed (200) or fail matricule lock (409), got {putResp.StatusCode}.");

            if (putResp.StatusCode == HttpStatusCode.Conflict)
            {
                using var errDoc = JsonDocument.Parse(await putResp.Content.ReadAsStringAsync());
                Assert.Equal("tenant.matricule_locked", errDoc.RootElement.GetProperty("code").GetString());
            }

            var currentProfile = await setupClient.GetFromJsonAsync<TenantProfileResponse>("/api/v1/tenant/profile");
            var finalInvoice = await setupClient.GetFromJsonAsync<InvoiceDetailResponse>($"/api/v1/invoices/{draft.Id}");

            Assert.Equal(currentProfile!.MatriculeFiscal, finalInvoice!.SupplierMatriculeFiscal);
            Assert.Equal(currentProfile.LegalName, finalInvoice.SupplierLegalName);
            Assert.Equal(currentProfile.Address, finalInvoice.SupplierAddress);
        }
    }

    [Fact]
    public async Task Idempotency_InvalidOrUnauthorizedRequest_StoresNoKeyAndAllowsRetryWithCorrectedBody()
    {
        var (tenantId, email, password) = await SeedAdminAsync(withProfile: true);
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        var jwt = await LoginAsync(client, email, password);

        const string reuseKey = "idem-non2xx-must-not-store-01";

        // 1. Unauthorized POST with valid key -> 401
        using (var unauthReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices") { Content = JsonContent.Create(DraftBody()) })
        {
            unauthReq.Headers.TryAddWithoutValidation("Idempotency-Key", reuseKey);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync(unauthReq)).StatusCode);
        }

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

        // 2. HTTP 400 validation failure (invalid quantity) with valid key -> leaves 0 keys
        using (var badReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices") { Content = JsonContent.Create(DraftBody(quantity: -5m)) })
        {
            badReq.Headers.TryAddWithoutValidation("Idempotency-Key", reuseKey);
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(badReq)).StatusCode);
        }

        // 3. Domain 422 failure (future issueDate) with same key -> rolls back, leaves 0 keys
        using (var domainErrReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices") { Content = JsonContent.Create(DraftBody(issueDate: "2099-01-01")) })
        {
            domainErrReq.Headers.TryAddWithoutValidation("Idempotency-Key", reuseKey);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, (await client.SendAsync(domainErrReq)).StatusCode);
        }

        await using (var dbCheck = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId)))
        {
            Assert.Equal(0, await dbCheck.IdempotencyKeys.CountAsync());
        }

        // 4. Corrected body with SAME Idempotency-Key -> succeeds 201 Created (no 422 mismatch)
        using (var okReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices") { Content = JsonContent.Create(DraftBody()) })
        {
            okReq.Headers.TryAddWithoutValidation("Idempotency-Key", reuseKey);
            var okResp = await client.SendAsync(okReq);
            Assert.Equal(HttpStatusCode.Created, okResp.StatusCode);
            Assert.False(okResp.Headers.Contains("Idempotent-Replayed"));
        }

        await using (var dbAfter = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId)))
        {
            Assert.Equal(1, await dbAfter.IdempotencyKeys.CountAsync());
        }
    }

    [Fact]
    public async Task Idempotency_HeldAdvisoryLockBeyondTimeout_Returns409InProgressWithRetryAfterAndRollsBack()
    {
        var (tenantId, email, password) = await SeedAdminAsync(withProfile: true);
        const string lockedKey = "idem-held-lock-timeout-test01";
        var counter = new UnitOfWorkCounter();

        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(Encoding.UTF8.GetBytes($"idempotency:{tenantId.Value:D}:{lockedKey}"), hash);
        var advisoryLockKey = BinaryPrimitives.ReadInt64LittleEndian(hash);

        using var factory = CreateApiFactory(configureServices: services =>
        {
            services.Configure<IdempotencyOptions>(o => o.LockTimeout = TimeSpan.FromMilliseconds(150));
            services.RemoveAll<IUnitOfWork>();
            services.AddScoped<IUnitOfWork>(_ => new TrackingUnitOfWork(_fixture.ConnectionString, counter));
        });
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        // Hold pg_advisory_xact_lock on an independent connection while request runs
        await using (var holderConn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await holderConn.OpenAsync();
            await using var holderTx = await holderConn.BeginTransactionAsync();
            await using (var cmd = holderConn.CreateCommand())
            {
                cmd.Transaction = holderTx;
                cmd.CommandText = "SELECT pg_advisory_xact_lock(@k);";
                cmd.Parameters.AddWithValue("@k", advisoryLockKey);
                await cmd.ExecuteNonQueryAsync();
            }

            counter.Reset();
            using var timedOutReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices") { Content = JsonContent.Create(DraftBody()) };
            timedOutReq.Headers.TryAddWithoutValidation("Idempotency-Key", lockedKey);
            var timedOutResp = await client.SendAsync(timedOutReq);

            Assert.Equal(HttpStatusCode.Conflict, timedOutResp.StatusCode);
            Assert.True(timedOutResp.Headers.TryGetValues("Retry-After", out var retryVals));
            Assert.Equal("1", retryVals!.Single());
            using var errDoc = JsonDocument.Parse(await timedOutResp.Content.ReadAsStringAsync());
            Assert.Equal("idempotency.in_progress", errDoc.RootElement.GetProperty("code").GetString());

            // Must have explicitly called RollbackAsync (never CommitAsync)
            Assert.Equal(1, Volatile.Read(ref counter.RollbackCalls));
            Assert.Equal(0, Volatile.Read(ref counter.CommitCalls));

            await holderTx.RollbackAsync();
        }

        // Timed-out transaction rolled back cleanly; retrying succeeds with 201 Created and commits
        await using (var dbCheck = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId)))
        {
            Assert.Equal(0, await dbCheck.IdempotencyKeys.CountAsync());
            Assert.Equal(0, await dbCheck.Invoices.CountAsync());
        }

        counter.Reset();
        using var retryReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices") { Content = JsonContent.Create(DraftBody()) };
        retryReq.Headers.TryAddWithoutValidation("Idempotency-Key", lockedKey);
        var retryResp = await client.SendAsync(retryReq);
        Assert.Equal(HttpStatusCode.Created, retryResp.StatusCode);
        Assert.Equal(1, Volatile.Read(ref counter.CommitCalls));
        Assert.Equal(0, Volatile.Read(ref counter.RollbackCalls));
    }

    private sealed class FirstCreateHoldAuditWriter(TaskCompletionSource<bool> enteredWrite) : IAuditLogWriter
    {
        private int _heldOnce;

        public async Task WriteAsync(AuditEntry entry, CancellationToken cancellationToken = default)
        {
            if (string.Equals(entry.Action, "TenantProfileCreated", StringComparison.Ordinal) &&
                Interlocked.Exchange(ref _heldOnce, 1) == 0)
            {
                enteredWrite.TrySetResult(true);
                await Task.Delay(150, cancellationToken);
            }
        }
    }

    [Fact]
    public async Task TenantProfile_ConcurrentFirstPuts_OneReturns201AndOneReturns409_Never500()
    {
        var (tenantId, email, password) = await SeedAdminAsync(withProfile: false);

        // 1. Deterministic two-request creation race: TX1 enters INSERT and signals before committing so TX2 enters INSERT -> 23505 -> 409 tenant.profile_conflict
        var enteredWrite = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        using (var deterministicFactory = CreateApiFactory(configureServices: services =>
        {
            services.RemoveAll<IAuditLogWriter>();
            services.AddScoped<IAuditLogWriter>(_ => new FirstCreateHoldAuditWriter(enteredWrite));
        }))
        {
            var c1 = deterministicFactory.CreateClient();
            var jwt = await LoginAsync(c1, email, password);
            c1.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
            var c2 = deterministicFactory.CreateClient();
            c2.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);

            var payload = new
            {
                legalName = "Concurrent Profile SARL",
                matriculeFiscal = "1234567/A/A/M/000",
                address = "Tunis"
            };

            var t1 = c1.PutAsJsonAsync("/api/v1/tenant/profile", payload);
            var completed = await Task.WhenAny(t1, enteredWrite.Task, Task.Delay(TimeSpan.FromSeconds(10)));
            Assert.Same(enteredWrite.Task, completed);
            var t2 = c2.PutAsJsonAsync("/api/v1/tenant/profile", payload);

            var responses = await Task.WhenAll(t1, t2);
            var codes = responses.Select(r => r.StatusCode).OrderBy(c => c).ToArray();

            Assert.Equal([HttpStatusCode.Created, HttpStatusCode.Conflict], codes);

            var conflictResp = responses.Single(r => r.StatusCode == HttpStatusCode.Conflict);
            using var doc = JsonDocument.Parse(await conflictResp.Content.ReadAsStringAsync());
            Assert.Equal("tenant.profile_conflict", doc.RootElement.GetProperty("code").GetString());
        }

        // 2. Unhooked 6-way parallel burst on a fresh tenant: one 201, remaining 409 or 428, never 500
        var (burstTenantId, burstEmail, burstPassword) = await SeedAdminAsync(withProfile: false);
        using var normalFactory = CreateApiFactory();
        var burstJwt = await LoginAsync(normalFactory.CreateClient(), burstEmail, burstPassword);

        var burstTasks = Enumerable.Range(0, 6).Select(async _ =>
        {
            var c = normalFactory.CreateClient();
            c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", burstJwt);
            return await c.PutAsJsonAsync("/api/v1/tenant/profile", new
            {
                legalName = "Burst Profile SARL",
                matriculeFiscal = "1234567/A/A/M/000",
                address = "Tunis"
            });
        });

        var burstResponses = await Task.WhenAll(burstTasks);
        Assert.Equal(1, burstResponses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.All(burstResponses, r => Assert.True(
            r.StatusCode is HttpStatusCode.Created or HttpStatusCode.Conflict or HttpStatusCode.PreconditionRequired,
            $"Unexpected status {r.StatusCode} during concurrent initial profile PUT."));

        await using var db = _fixture.CreateInvoicingContext(new FixedTenantContext(burstTenantId));
        Assert.Single(await db.TenantProfiles.ToListAsync());
    }

    [Fact]
    public async Task TenantProfile_PutWithIfMatchWhenAbsent_Returns412WithoutCreatingRow()
    {
        var (tenantId, email, password) = await SeedAdminAsync(withProfile: false);
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        using var req = new HttpRequestMessage(HttpMethod.Put, "/api/v1/tenant/profile")
        {
            Content = JsonContent.Create(new
            {
                legalName = "Should Not Create",
                matriculeFiscal = "1234567/A/A/M/000",
                address = "Tunis"
            })
        };
        req.Headers.TryAddWithoutValidation("If-Match", "\"AAAAAA\"");

        var resp = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.PreconditionFailed, resp.StatusCode);
        using (var doc = JsonDocument.Parse(await resp.Content.ReadAsStringAsync()))
        {
            Assert.Equal("invoice.precondition_failed", doc.RootElement.GetProperty("code").GetString());
        }

        await using var db = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId));
        Assert.Empty(await db.TenantProfiles.ToListAsync());
    }

    [Fact]
    public async Task Issue_BlocksOnProfileRowForUpdateLock_ThenResnapshotsUpdatedSupplierOnCommit()
    {
        var (tenantId, email, password) = await SeedAdminAsync(withProfile: true, matriculeFiscal: "1234567/A/A/M/000");
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client, email, password));

        var draft = await (await client.PostAsJsonAsync("/api/v1/invoices", DraftBody())).Content.ReadFromJsonAsync<InvoiceDetailResponse>();

        const string updatedMf = "9876543/B/B/M/000";
        const string updatedName = "Locked Update Supplier SARL";
        const string updatedAddress = "99 Avenue Bourguiba, Sfax";

        Task<HttpResponseMessage> issueTask;
        await using (var rawConn = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await rawConn.OpenAsync();
            await using var rawTx = await rawConn.BeginTransactionAsync();

            await using (var lockCmd = rawConn.CreateCommand())
            {
                lockCmd.Transaction = rawTx;
                lockCmd.CommandText = "SELECT tenant_id FROM invoicing.tenant_profiles WHERE tenant_id = @t FOR UPDATE;";
                lockCmd.Parameters.AddWithValue("@t", tenantId.Value);
                Assert.NotNull(await lockCmd.ExecuteScalarAsync());
            }

            issueTask = client.PostAsync($"/api/v1/invoices/{draft!.Id}/issue", null);
            await Task.Delay(500);

            // Issue must block on FOR SHARE of invoicing.tenant_profiles until raw FOR UPDATE tx releases
            Assert.False(issueTask.IsCompleted);

            await using (var updateCmd = rawConn.CreateCommand())
            {
                updateCmd.Transaction = rawTx;
                updateCmd.CommandText = @"
UPDATE invoicing.tenant_profiles
SET matricule_fiscal = @mf, legal_name = @name, address = @addr, updated_at = NOW()
WHERE tenant_id = @t;";
                updateCmd.Parameters.AddWithValue("@mf", updatedMf);
                updateCmd.Parameters.AddWithValue("@name", updatedName);
                updateCmd.Parameters.AddWithValue("@addr", updatedAddress);
                updateCmd.Parameters.AddWithValue("@t", tenantId.Value);
                Assert.Equal(1, await updateCmd.ExecuteNonQueryAsync());
            }

            await rawTx.CommitAsync();
        }

        var issueResp = await issueTask;
        Assert.Equal(HttpStatusCode.OK, issueResp.StatusCode);
        var issuedDto = await issueResp.Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        Assert.Equal(updatedMf, issuedDto!.SupplierMatriculeFiscal);
        Assert.Equal(updatedName, issuedDto.SupplierLegalName);
        Assert.Equal(updatedAddress, issuedDto.SupplierAddress);

        await using var db = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantId));
        var persisted = await db.Invoices.Include(i => i.Lines).SingleAsync(i => i.Id == new Modules.Invoicing.InvoiceId(draft.Id));
        Assert.Equal(updatedMf, persisted.SupplierMatriculeFiscal);
        Assert.Equal(updatedName, persisted.SupplierLegalName);
        Assert.Equal(updatedAddress, persisted.SupplierAddress);
        Assert.True(persisted.VerifyContentHash());
    }

    [Fact]
    public async Task TenantProfilePut_BlocksOnProfileRowForShareLock_ThenSucceedsOrReturnsMatriculeLockedAfterIssueCommit()
    {
        // Case 1: Raw transaction holds FOR SHARE and rolls back (no issued doc) -> PUT blocks > 500 ms, then returns 200 OK
        var (t1, e1, p1) = await SeedAdminAsync(withProfile: true, matriculeFiscal: "1234567/A/A/M/000");
        using var factory = CreateApiFactory();
        var client1 = factory.CreateClient();
        client1.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client1, e1, p1));
        var etag1 = (await client1.GetAsync("/api/v1/tenant/profile")).Headers.ETag!.ToString();

        Task<HttpResponseMessage> putTask1;
        await using (var rawConn1 = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await rawConn1.OpenAsync();
            await using var rawTx1 = await rawConn1.BeginTransactionAsync();

            await using (var shareCmd = rawConn1.CreateCommand())
            {
                shareCmd.Transaction = rawTx1;
                shareCmd.CommandText = "SELECT tenant_id FROM invoicing.tenant_profiles WHERE tenant_id = @t FOR SHARE;";
                shareCmd.Parameters.AddWithValue("@t", t1.Value);
                Assert.NotNull(await shareCmd.ExecuteScalarAsync());
            }

            putTask1 = Task.Run(async () =>
            {
                using var req = new HttpRequestMessage(HttpMethod.Put, "/api/v1/tenant/profile")
                {
                    Content = JsonContent.Create(new
                    {
                        legalName = "Updated After Share Rollback SARL",
                        matriculeFiscal = "9876543/B/B/M/000",
                        address = "Tunis 1"
                    })
                };
                req.Headers.TryAddWithoutValidation("If-Match", etag1);
                return await client1.SendAsync(req);
            });

            await Task.Delay(500);
            Assert.False(putTask1.IsCompleted);

            await rawTx1.RollbackAsync();
        }

        var putResp1 = await putTask1;
        Assert.Equal(HttpStatusCode.OK, putResp1.StatusCode);
        var updated1 = await putResp1.Content.ReadFromJsonAsync<TenantProfileResponse>();
        Assert.Equal("9876543/B/B/M/000", updated1!.MatriculeFiscal);

        // Case 2: Raw transaction holds FOR SHARE on profile while issuing a draft -> PUT blocks > 500 ms before hasIssuedDocument check,
        // then sees the committed Issued document and returns 409 tenant.matricule_locked
        var (t2, e2, p2) = await SeedAdminAsync(withProfile: true, matriculeFiscal: "1234567/A/A/M/000");
        var client2 = factory.CreateClient();
        client2.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", await LoginAsync(client2, e2, p2));

        var draft = await (await client2.PostAsJsonAsync("/api/v1/invoices", DraftBody())).Content.ReadFromJsonAsync<InvoiceDetailResponse>();
        var etag2 = (await client2.GetAsync("/api/v1/tenant/profile")).Headers.ETag!.ToString();

        Task<HttpResponseMessage> putTask2;
        await using (var rawConn2 = new NpgsqlConnection(_fixture.ConnectionString))
        {
            await rawConn2.OpenAsync();
            await using var rawTx2 = await rawConn2.BeginTransactionAsync();

            await using (var shareCmd = rawConn2.CreateCommand())
            {
                shareCmd.Transaction = rawTx2;
                shareCmd.CommandText = "SELECT tenant_id FROM invoicing.tenant_profiles WHERE tenant_id = @t FOR SHARE;";
                shareCmd.Parameters.AddWithValue("@t", t2.Value);
                Assert.NotNull(await shareCmd.ExecuteScalarAsync());
            }

            putTask2 = Task.Run(async () =>
            {
                using var req = new HttpRequestMessage(HttpMethod.Put, "/api/v1/tenant/profile")
                {
                    Content = JsonContent.Create(new
                    {
                        legalName = "Should Be Rejected SARL",
                        matriculeFiscal = "9876543/B/B/M/000",
                        address = "Tunis 2"
                    })
                };
                req.Headers.TryAddWithoutValidation("If-Match", etag2);
                return await client2.SendAsync(req);
            });

            await Task.Delay(500);
            Assert.False(putTask2.IsCompleted);

            await using (var issueSqlCmd = rawConn2.CreateCommand())
            {
                issueSqlCmd.Transaction = rawTx2;
                issueSqlCmd.CommandText = @"
UPDATE invoicing.invoices
SET status = 2,
    number = 'FAC-2026-000001',
    issued_at = NOW(),
    total_excl_tax = 100.000,
    total_vat = 19.000,
    fiscal_stamp = 1.000,
    total_payable = 120.000,
    line_results = '[]'::jsonb,
    vat_summaries = '[]'::jsonb,
    content_hash = '1122334455667788990011223344556677889900112233445566778899001122'
WHERE id = @id;";
                issueSqlCmd.Parameters.AddWithValue("@id", draft!.Id);
                Assert.Equal(1, await issueSqlCmd.ExecuteNonQueryAsync());
            }

            await rawTx2.CommitAsync();
        }

        var putResp2 = await putTask2;
        Assert.Equal(HttpStatusCode.Conflict, putResp2.StatusCode);
        using (var errDoc = JsonDocument.Parse(await putResp2.Content.ReadAsStringAsync()))
        {
            Assert.Equal("tenant.matricule_locked", errDoc.RootElement.GetProperty("code").GetString());
        }

        var profileAfter = await client2.GetFromJsonAsync<TenantProfileResponse>("/api/v1/tenant/profile");
        Assert.Equal("1234567/A/A/M/000", profileAfter!.MatriculeFiscal);
    }
}
