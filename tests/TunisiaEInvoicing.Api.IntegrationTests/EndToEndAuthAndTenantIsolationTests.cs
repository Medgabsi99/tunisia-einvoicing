namespace TunisiaEInvoicing.Api.IntegrationTests;

using System;
using System.Collections.Concurrent;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using TunisiaEInvoicing.Api.Endpoints;
using TunisiaEInvoicing.Api.Persistence;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Domain;
using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;
using Xunit;

[Collection(ApiPostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class EndToEndAuthAndTenantIsolationTests
{
    private readonly ApiPostgresFixture _fixture;

    public EndToEndAuthAndTenantIsolationTests(ApiPostgresFixture fixture)
    {
        _fixture = fixture;
    }

    private sealed class FixedTenantContext : ITenantContext
    {
        public TenantId CurrentTenantId { get; }

        public FixedTenantContext(TenantId tenantId) => CurrentTenantId = tenantId;
    }

    private sealed class InMemoryLogSink : ILogEventSink
    {
        public ConcurrentBag<LogEvent> Events { get; } = new();

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private sealed record SeededCrossTenantFixture(
        TenantId TenantA,
        TenantId TenantB,
        Guid AdminAId,
        string AdminAEmail,
        Guid AccountantAId,
        Guid AccountantBId,
        string Password);

    private async Task<SeededCrossTenantFixture> SeedTwoTenantsAsync()
    {
        var tenantA = TenantId.New();
        var tenantB = TenantId.New();
        var hasher = new PasswordHasher<User>();
        const string password = "StrongTenantP@ss#2026!";

        var adminAId = Guid.NewGuid();
        var accountantAId = Guid.NewGuid();
        var adminBId = Guid.NewGuid();
        var accountantBId = Guid.NewGuid();

        var adminAEmail = $"admin-a-{Guid.NewGuid():N}@tenant-a.tn";
        var accountantAEmail = $"acct-a-{Guid.NewGuid():N}@tenant-a.tn";
        var adminBEmail = $"admin-b-{Guid.NewGuid():N}@tenant-b.tn";
        var accountantBEmail = $"acct-b-{Guid.NewGuid():N}@tenant-b.tn";

        await using (var db = _fixture.CreateIdentityContext())
        {
            var now = DateTimeOffset.UtcNow;
            db.Users.AddRange(
                new User(adminAId, tenantA, adminAEmail, hasher.HashPassword(null!, password), UserRole.Admin, now, isActive: true),
                new User(accountantAId, tenantA, accountantAEmail, hasher.HashPassword(null!, password), UserRole.Accountant, now, isActive: true),
                new User(adminBId, tenantB, adminBEmail, hasher.HashPassword(null!, password), UserRole.Admin, now, isActive: true),
                new User(accountantBId, tenantB, accountantBEmail, hasher.HashPassword(null!, password), UserRole.Accountant, now, isActive: true));
            await db.SaveChangesAsync();
        }

        return new SeededCrossTenantFixture(tenantA, tenantB, adminAId, adminAEmail, accountantAId, accountantBId, password);
    }

    private WebApplicationFactory<Program> CreateApiFactory()
    {
        return _fixture.CreateApiFactory();
    }

    private static async Task<string> LoginAsync(HttpClient client, string email, string password)
    {
        var loginResp = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, password));
        Assert.Equal(HttpStatusCode.OK, loginResp.StatusCode);

        var loginBody = await loginResp.Content.ReadFromJsonAsync<LoginResponse>();
        Assert.NotNull(loginBody);
        Assert.False(string.IsNullOrWhiteSpace(loginBody.AccessToken));
        return loginBody.AccessToken;
    }

    [Fact]
    public async Task CrossTenant_TenantA_CannotReadTenantBUser_Returns404ProblemDetails()
    {
        var data = await SeedTwoTenantsAsync();
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        var tokenA = await LoginAsync(client, data.AdminAEmail, data.Password);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);

        var crossReadResp = await client.GetAsync($"/api/v1/verification/users/{data.AccountantBId}");

        Assert.Equal(HttpStatusCode.NotFound, crossReadResp.StatusCode);
        Assert.Equal("application/problem+json", crossReadResp.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task CrossTenant_TenantA_CannotDeactivateTenantBUser_Returns404AndLeavesTenantBUserActiveInPostgres()
    {
        var data = await SeedTwoTenantsAsync();
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        var tokenA = await LoginAsync(client, data.AdminAEmail, data.Password);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);

        var crossModResp = await client.PostAsJsonAsync(
            $"/api/v1/verification/users/{data.AccountantBId}/deactivate",
            new ConflictingTenantBody(null, "cross-tenant-deactivate"));

        Assert.Equal(HttpStatusCode.NotFound, crossModResp.StatusCode);
        Assert.Equal("application/problem+json", crossModResp.Content.Headers.ContentType?.MediaType);

        // Verify directly in PostgreSQL that Tenant B's user remained completely untouched (is_active = true)
        await using var verifyDb = _fixture.CreateIdentityContext();
        var tenantBUser = await verifyDb.Users.IgnoreQueryFilters().FirstAsync(u => u.Id == data.AccountantBId);
        Assert.True(tenantBUser.IsActive);
    }

    [Fact]
    public async Task CrossTenant_ConflictingTenantIdInHeader_IsIgnored_UsesTokenClaim()
    {
        var data = await SeedTwoTenantsAsync();
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        var tokenA = await LoginAsync(client, data.AdminAEmail, data.Password);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);

        // 1. Targeting Tenant B's user while spoofing X-Tenant-Id: TenantB STILL returns 404 and leaves B untouched
        using (var reqB = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/verification/users/{data.AccountantBId}"))
        {
            reqB.Headers.Add("X-Tenant-Id", data.TenantB.Value.ToString());
            var respB = await client.SendAsync(reqB);
            Assert.Equal(HttpStatusCode.NotFound, respB.StatusCode);
        }

        // 2. Targeting Tenant A's own user while spoofing X-Tenant-Id: TenantB STILL resolves Tenant A and returns 200
        using (var reqA = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/verification/users/{data.AccountantAId}"))
        {
            reqA.Headers.Add("X-Tenant-Id", data.TenantB.Value.ToString());
            var respA = await client.SendAsync(reqA);
            Assert.Equal(HttpStatusCode.OK, respA.StatusCode);
            var dtoA = await respA.Content.ReadFromJsonAsync<UserDto>();
            Assert.NotNull(dtoA);
            Assert.Equal(data.TenantA.Value, dtoA.TenantId);
        }
    }

    [Fact]
    public async Task CrossTenant_ConflictingTenantIdInQueryString_IsIgnored_UsesTokenClaim()
    {
        var data = await SeedTwoTenantsAsync();
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        var tokenA = await LoginAsync(client, data.AdminAEmail, data.Password);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);

        // 1. Query param ?tenant_id=TenantB CANNOT grant access to Tenant B's user
        var respB = await client.GetAsync($"/api/v1/verification/users/{data.AccountantBId}?tenant_id={data.TenantB.Value}");
        Assert.Equal(HttpStatusCode.NotFound, respB.StatusCode);

        // 2. Query param ?tenant_id=TenantB DOES NOT divert access away from Tenant A's own user
        var respA = await client.GetAsync($"/api/v1/verification/users/{data.AccountantAId}?tenant_id={data.TenantB.Value}");
        Assert.Equal(HttpStatusCode.OK, respA.StatusCode);
        var dtoA = await respA.Content.ReadFromJsonAsync<UserDto>();
        Assert.NotNull(dtoA);
        Assert.Equal(data.TenantA.Value, dtoA.TenantId);
    }

    [Fact]
    public async Task CrossTenant_ConflictingTenantIdInBody_IsIgnored_UsesTokenClaim()
    {
        var data = await SeedTwoTenantsAsync();
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();
        var tokenA = await LoginAsync(client, data.AdminAEmail, data.Password);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenA);

        // 1. Body TenantId=TenantB CANNOT deactivate Tenant B's user
        var respB = await client.PostAsJsonAsync(
            $"/api/v1/verification/users/{data.AccountantBId}/deactivate",
            new ConflictingTenantBody(data.TenantB.Value, "spoofed-body-tenant"));
        Assert.Equal(HttpStatusCode.NotFound, respB.StatusCode);

        // 2. Body TenantId=TenantB DOES NOT stop mutating Tenant A's user under Tenant A's token claim
        var respA = await client.PostAsJsonAsync(
            $"/api/v1/verification/users/{data.AccountantAId}/deactivate",
            new ConflictingTenantBody(data.TenantB.Value, "spoofed-body-tenant"));
        Assert.Equal(HttpStatusCode.OK, respA.StatusCode);

        await using var verifyDb = _fixture.CreateIdentityContext();
        var acctA = await verifyDb.Users.IgnoreQueryFilters().FirstAsync(u => u.Id == data.AccountantAId);
        var acctB = await verifyDb.Users.IgnoreQueryFilters().FirstAsync(u => u.Id == data.AccountantBId);
        Assert.False(acctA.IsActive);
        Assert.True(acctB.IsActive);
    }

    [Fact]
    public async Task SuccessfulLogin_WithRealPostgres_RecordsAuditLogWithUserIdAndWithoutEmailPii()
    {
        var data = await SeedTwoTenantsAsync();
        using var factory = CreateApiFactory();
        var client = factory.CreateClient();

        _ = await LoginAsync(client, data.AdminAEmail, data.Password);

        await using var auditDb = _fixture.CreateAuditContext();
        var loginAudit = await auditDb.AuditLogs
            .FirstOrDefaultAsync(a => a.TenantId == data.TenantA.Value && a.EntityId == data.AdminAId.ToString() && a.Action == "UserLoginSuccess");

        Assert.NotNull(loginAudit);
        Assert.NotNull(loginAudit.Details);
        Assert.Contains(data.AdminAId.ToString(), loginAudit.Details, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(data.AdminAEmail, loginAudit.Details, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IssueInvoiceService_WithClaimsTenantContextFromToken_EnforcesTenantIsolationAndFiresMismatchGuard()
    {
        var tenantA = TenantId.New();
        var tenantB = TenantId.New();
        var hasher = new PasswordHasher<User>();
        const string password = "StrongTenantP@ss#2026!";
        var adminAEmail = $"issuer-a-{Guid.NewGuid():N}@tenant-a.tn";
        Guid tenantBDraftId;

        await using (var idDb = _fixture.CreateIdentityContext())
        {
            idDb.Users.Add(new User(
                Guid.NewGuid(),
                tenantA,
                adminAEmail,
                hasher.HashPassword(null!, password),
                UserRole.Admin,
                DateTimeOffset.UtcNow));
            await idDb.SaveChangesAsync();
        }

        await using (var invDb = _fixture.CreateInvoicingContext(new FixedTenantContext(tenantB)))
        {
            var customer = new Customer("Tenant B SARL", "Sfax", "7654321/B/B/M/000");
            var draft = Invoice.CreateDraft(tenantB, new DateOnly(2026, 4, 15), "1234567/A/A/M/000", customer);
            draft.AddLine(new InvoiceLine(Guid.NewGuid(), "Audit Service", 1m, 500m, 0.19m));
            invDb.Invoices.Add(draft);
            await invDb.SaveChangesAsync();
            tenantBDraftId = draft.Id.Value;
        }

        using var factory = CreateApiFactory();

        var client = factory.CreateClient();
        var tokenA = await LoginAsync(client, adminAEmail, password);

        await using var scope = factory.Services.CreateAsyncScope();
        var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
        var principalA = await tokenService.ValidateTokenToPrincipalAsync(tokenA);

        var httpContextAccessor = scope.ServiceProvider.GetRequiredService<IHttpContextAccessor>();
        httpContextAccessor.HttpContext = new DefaultHttpContext { User = principalA };

        var tenantContext = scope.ServiceProvider.GetRequiredService<ITenantContext>();
        Assert.Equal(tenantA, tenantContext.CurrentTenantId);

        var issueService = scope.ServiceProvider.GetRequiredService<IIssueInvoiceService>();

        // 1. Passing Tenant B in IssueInvoiceCommand while authenticated as Tenant A MUST fire mismatch guard
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            issueService.IssueInvoiceAsync(new IssueInvoiceCommand(tenantB.Value, tenantBDraftId)));
        Assert.Contains("Cross-tenant access violation", ex.Message, StringComparison.Ordinal);

        // 2. Passing Tenant A from token against Tenant B's invoice ID MUST return not found
        var result = await issueService.IssueInvoiceAsync(new IssueInvoiceCommand(tenantA.Value, tenantBDraftId));
        Assert.False(result.IsSuccess);
        Assert.Null(result.InvoiceNumber);
        Assert.Contains("not found", result.Error!, StringComparison.OrdinalIgnoreCase);

        // 3. Confirm Tenant B's invoice stayed Draft and number_sequences remained untouched
        await using var verifyConn = new NpgsqlConnection(_fixture.ConnectionString);
        await verifyConn.OpenAsync();
        await using (var cmd = verifyConn.CreateCommand())
        {
            cmd.CommandText = "SELECT status, number FROM invoicing.invoices WHERE id = @id;";
            cmd.Parameters.AddWithValue("id", tenantBDraftId);
            await using var reader = await cmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal((short)InvoiceStatus.Draft, reader.GetInt16(0));
            Assert.True(reader.IsDBNull(1));
        }

        await using (var seqCmd = verifyConn.CreateCommand())
        {
            seqCmd.CommandText = "SELECT COUNT(*) FROM invoicing.number_sequences WHERE tenant_id = @tA OR tenant_id = @tB;";
            seqCmd.Parameters.AddWithValue("tA", tenantA.Value);
            seqCmd.Parameters.AddWithValue("tB", tenantB.Value);
            var seqCount = Convert.ToInt32(await seqCmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            Assert.Equal(0, seqCount);
        }
    }

    [Fact]
    public async Task EndToEndLoginAndAuthenticatedCalls_WithRealPostgres_LogsNoPasswordsHashesOrTokens()
    {
        var tenantId = TenantId.New();
        var hasher = new PasswordHasher<User>();
        const string rawPassword = "RealPostgresLogHygiene#2026!";
        var email = $"loghygiene-{Guid.NewGuid():N}@tenant.tn";
        var userId = Guid.NewGuid();
        var passwordHash = hasher.HashPassword(null!, rawPassword);

        await using (var db = _fixture.CreateIdentityContext())
        {
            db.Users.Add(new User(userId, tenantId, email, passwordHash, UserRole.Admin, DateTimeOffset.UtcNow));
            await db.SaveChangesAsync();
        }

        var sink = new InMemoryLogSink();

        using var factory = _fixture.CreateApiFactory(builder =>
        {
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILogEventSink>(sink);
            });
        });

        var client = factory.CreateClient();

        var failedResp = await client.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(email, rawPassword + "_wrong"));
        Assert.Equal(HttpStatusCode.Unauthorized, failedResp.StatusCode);

        var jwt = await LoginAsync(client, email, rawPassword);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", jwt);
        var meResp = await client.GetAsync("/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.OK, meResp.StatusCode);
        var userResp = await client.GetAsync($"/api/v1/verification/users/{userId}");
        Assert.Equal(HttpStatusCode.OK, userResp.StatusCode);

        Assert.NotEmpty(sink.Events);
        Assert.Contains(sink.Events, e => e.RenderMessage(CultureInfo.InvariantCulture).Contains("/api/v1/auth/login", StringComparison.Ordinal));
        Assert.Contains(sink.Events, e => e.RenderMessage(CultureInfo.InvariantCulture).Contains("/api/v1/auth/me", StringComparison.Ordinal));

        foreach (var logEvent in sink.Events)
        {
            var rendered = logEvent.RenderMessage(CultureInfo.InvariantCulture);
            Assert.DoesNotContain(rawPassword, rendered, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(passwordHash, rendered, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(jwt, rendered, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain($"Bearer {jwt}", rendered, StringComparison.OrdinalIgnoreCase);

            foreach (var prop in logEvent.Properties)
            {
                var propVal = prop.Value.ToString();
                Assert.DoesNotContain(rawPassword, propVal, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(passwordHash, propVal, StringComparison.OrdinalIgnoreCase);
                Assert.DoesNotContain(jwt, propVal, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    [Fact]
    public async Task DevUserSeeding_OptInViaWebHostStartup_AllowsAdminLoginAndAuthenticatedVerification()
    {
        const string devSeedPassword = "E2EDevSeedPassword#2026!";

        await using (var cleanDb = _fixture.CreateIdentityContext())
        {
            var existing = await cleanDb.Users.IgnoreQueryFilters()
                .Where(u => u.TenantId == DevTenantContext.DefaultTenantId)
                .ToListAsync();
            cleanDb.Users.RemoveRange(existing);
            await cleanDb.SaveChangesAsync();
        }

        // HTTP WebHost startup MUST NOT execute migrations/seeding on runtime role even if APPLY_MIGRATIONS/SEED_DEV_USERS=true.
        using (var noSeedWebFactory = _fixture.CreateApiFactory(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("APPLY_MIGRATIONS", "true");
            builder.UseSetting("SEED_DEV_USERS", "true");
            builder.UseSetting("DEV_SEED_PASSWORD", devSeedPassword);
        }))
        {
            var unseededClient = noSeedWebFactory.CreateClient();
            var preSeedLogin = await unseededClient.PostAsJsonAsync(
                "/api/v1/auth/login",
                new LoginRequest("admin@tunisia-einvoicing.local", devSeedPassword));
            Assert.Equal(HttpStatusCode.Unauthorized, preSeedLogin.StatusCode);
        }

        // Owner '--migrate --respect-apply-flag' CLI performs migrations, role reconciliation, and Development seeding.
        var migConfig = new ConfigurationBuilder()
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
            var exitCode = await DatabaseMigrationCli.RunAsync(
                migConfig,
                new SimpleHostEnv(Environments.Development),
                respectApplyFlag: true,
                migLogger);
            Assert.Equal(0, exitCode);
        }

        using var factory = _fixture.CreateApiFactory(builder =>
        {
            builder.UseEnvironment("Development");
        });

        var client = factory.CreateClient();

        var unauthResp = await client.GetAsync("/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

        var token = await LoginAsync(client, "admin@tunisia-einvoicing.local", devSeedPassword);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        var meResp = await client.GetAsync("/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.OK, meResp.StatusCode);

        var permResp = await client.GetAsync("/api/v1/verification/permissions/user-manage");
        Assert.Equal(HttpStatusCode.OK, permResp.StatusCode);
    }

    private sealed class SimpleHostEnv(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "TunisiaEInvoicing.Api.IntegrationTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
