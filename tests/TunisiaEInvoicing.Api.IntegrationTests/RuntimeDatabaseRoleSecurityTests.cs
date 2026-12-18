namespace TunisiaEInvoicing.Api.IntegrationTests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using TunisiaEInvoicing.Api.Endpoints;
using TunisiaEInvoicing.Api.Logging;
using TunisiaEInvoicing.Api.Persistence;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Domain;
using Xunit;

[Collection(ApiPostgresDatabaseTestDefinition.Name)]
[Trait("Category", "Integration")]
public sealed class RuntimeDatabaseRoleSecurityTests
{
    private readonly ApiPostgresFixture _fixture;

    public RuntimeDatabaseRoleSecurityTests(ApiPostgresFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task RuntimeConnection_ConnectsAsLeastPrivilegeNonOwnerRole_AndOwnsZeroTables()
    {
        await using var conn = new NpgsqlConnection(_fixture.RuntimeConnectionString);
        await conn.OpenAsync();

        await using (var whoCmd = conn.CreateCommand())
        {
            whoCmd.CommandText = "SELECT current_user;";
            var currentUser = (string?)await whoCmd.ExecuteScalarAsync();
            Assert.Equal(ApiPostgresFixture.RuntimeRoleName, currentUser);
            Assert.NotEqual("postgres", currentUser);
        }

        await using (var attrCmd = conn.CreateCommand())
        {
            attrCmd.CommandText = @"
SELECT rolsuper, rolcreatedb, rolcreaterole, rolinherit, rolbypassrls, rolreplication, rolcanlogin
FROM pg_roles
WHERE rolname = current_user;";
            await using var reader = await attrCmd.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.False(reader.GetBoolean(0)); // NOSUPERUSER
            Assert.False(reader.GetBoolean(1)); // NOCREATEDB
            Assert.False(reader.GetBoolean(2)); // NOCREATEROLE
            Assert.False(reader.GetBoolean(3)); // NOINHERIT
            Assert.False(reader.GetBoolean(4)); // NOBYPASSRLS
            Assert.False(reader.GetBoolean(5)); // NOREPLICATION
            Assert.True(reader.GetBoolean(6));  // LOGIN
        }

        await using (var ownerCmd = conn.CreateCommand())
        {
            ownerCmd.CommandText = @"
SELECT COUNT(*)
FROM pg_tables
WHERE schemaname IN ('invoicing', 'taxation', 'audit', 'identity', 'submission')
  AND tableowner = current_user;";
            var ownedCount = Convert.ToInt64(await ownerCmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            Assert.Equal(0, ownedCount);
        }
    }

    [Fact]
    public async Task RuntimeRole_ExecutesFullEndToEndApiAndSubmissionLifecycle_AndVerifiesAuditChain()
    {
        var tenantId = TenantId.New();
        var hasher = new PasswordHasher<User>();
        const string password = "RuntimeRoleP@ss#2026!";
        var adminEmail = $"rt-adm-{Guid.NewGuid():N}@tenant.tn";
        var auditorEmail = $"rt-aud-{Guid.NewGuid():N}@tenant.tn";

        await using (var idDb = _fixture.CreateIdentityContext())
        {
            var now = DateTimeOffset.UtcNow;
            idDb.Users.AddRange(
                new User(Guid.NewGuid(), tenantId, adminEmail, hasher.HashPassword(null!, password), UserRole.Admin, now, true),
                new User(Guid.NewGuid(), tenantId, auditorEmail, hasher.HashPassword(null!, password), UserRole.Auditor, now, true));
            await idDb.SaveChangesAsync();
        }

        using var factory = _fixture.CreateApiFactory();
        var adminClient = factory.CreateClient();
        var auditorClient = factory.CreateClient();

        // 1. Login exercises identity.users SELECT & reset path under tunisia_app
        var adminLogin = await (await adminClient.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(adminEmail, password)))
            .Content.ReadFromJsonAsync<LoginResponse>();
        var auditorLogin = await (await auditorClient.PostAsJsonAsync("/api/v1/auth/login", new LoginRequest(auditorEmail, password)))
            .Content.ReadFromJsonAsync<LoginResponse>();
        Assert.NotNull(adminLogin);
        Assert.NotNull(auditorLogin);

        adminClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", adminLogin!.AccessToken);
        auditorClient.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", auditorLogin!.AccessToken);

        // 2. Supplier profile create (INSERT on invoicing.tenant_profiles + audit_logs)
        Assert.Equal(HttpStatusCode.Created, (await adminClient.PutAsJsonAsync("/api/v1/tenant/profile", new
        {
            legalName = "Runtime Role Supplier SARL",
            matriculeFiscal = "1234567/A/A/M/000",
            address = "25 Avenue Mohamed V, Tunis"
        })).StatusCode);

        // 3. Draft create with Idempotency-Key (INSERT invoicing.invoices, invoice_lines, idempotency_keys) + replay
        using var createReq = new HttpRequestMessage(HttpMethod.Post, "/api/v1/invoices")
        {
            Content = JsonContent.Create(new
            {
                issueDate = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                customer = new
                {
                    name = "Runtime Role Client SA",
                    address = "Sousse 4000",
                    matriculeFiscal = "7654321/B/B/M/000"
                },
                lines = new[]
                {
                    new { description = "Line 1", quantity = 1.000m, unitPriceExclTax = 100.000m, vatRate = 0.19m }
                }
            })
        };
        createReq.Headers.Add("Idempotency-Key", $"rt-role-key-{Guid.NewGuid():N}");
        var createResp = await adminClient.SendAsync(createReq);
        Assert.Equal(HttpStatusCode.Created, createResp.StatusCode);

        var createdJson = await createResp.Content.ReadFromJsonAsync<JsonElement>();
        var invoiceId = createdJson.GetProperty("id").GetGuid();
        var etag = createResp.Headers.ETag?.Tag;
        Assert.False(string.IsNullOrWhiteSpace(etag));

        // 4. Draft replace with If-Match (DELETE + INSERT invoice_lines + UPDATE invoices + audit)
        using var replaceReq = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/invoices/{invoiceId}")
        {
            Content = JsonContent.Create(new
            {
                issueDate = DateOnly.FromDateTime(DateTime.UtcNow).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                customer = new
                {
                    name = "Runtime Role Client SA Updated",
                    address = "Sfax 3000",
                    matriculeFiscal = "7654321/B/B/M/000"
                },
                lines = new[]
                {
                    new { description = "Updated Line 1", quantity = 2.000m, unitPriceExclTax = 150.000m, vatRate = 0.19m }
                }
            })
        };
        replaceReq.Headers.TryAddWithoutValidation("If-Match", etag);
        var replaceResp = await adminClient.SendAsync(replaceReq);
        Assert.Equal(HttpStatusCode.OK, replaceResp.StatusCode);

        // 5. Issue (number_sequences upsert + outbox_messages INSERT + invoices UPDATE + audit_logs INSERT)
        Assert.Equal(HttpStatusCode.OK, (await adminClient.PostAsync($"/api/v1/invoices/{invoiceId}/issue", null)).StatusCode);

        // 6. Sign + PDF
        Assert.Equal(HttpStatusCode.OK, (await adminClient.PostAsync($"/api/v1/invoices/{invoiceId}/sign", null)).StatusCode);
        var pdfResp = await auditorClient.GetAsync($"/api/v1/invoices/{invoiceId}/pdf");
        Assert.Equal(HttpStatusCode.OK, pdfResp.StatusCode);
        Assert.Equal("application/pdf", pdfResp.Content.Headers.ContentType?.MediaType);

        // 7. Submit enqueue (submission.submissions INSERT + invoicing.invoices UPDATE + audit_logs INSERT)
        Assert.Equal(HttpStatusCode.Accepted, (await adminClient.PostAsync($"/api/v1/invoices/{invoiceId}/submit", null)).StatusCode);

        // 8. Simulate exhausted DeadLettered row via owner, then resubmit via runtime role API
        await using (var ownerConn = new NpgsqlConnection(_fixture.AdminConnectionString))
        {
            await ownerConn.OpenAsync();
            await using var dlCmd = ownerConn.CreateCommand();
            dlCmd.CommandText = @"
UPDATE submission.submissions
SET state = 5, attempt_count = 6, last_error_code = 'simulated_timeout', lease_expires_at = NULL, claim_token = NULL
WHERE tenant_id = @tenantId AND invoice_id = @invoiceId;";
            dlCmd.Parameters.AddWithValue("@tenantId", tenantId.Value);
            dlCmd.Parameters.AddWithValue("@invoiceId", invoiceId);
            Assert.Equal(1, await dlCmd.ExecuteNonQueryAsync());
        }

        var resubmitResp = await adminClient.PostAsync($"/api/v1/invoices/{invoiceId}/submission/resubmit", null);
        Assert.Equal(HttpStatusCode.Accepted, resubmitResp.StatusCode);

        // 9. Auditor queries audit list & verifies SHA-256 hash chain under runtime role
        var verifyResp = await auditorClient.GetAsync("/api/v1/audit/verify");
        Assert.Equal(HttpStatusCode.OK, verifyResp.StatusCode);
        var verify = await verifyResp.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(verify.GetProperty("isValid").GetBoolean(), verify.TryGetProperty("failureReason", out var reason) ? reason.GetString() : null);
        Assert.True(verify.GetProperty("entryCount").GetInt64() >= 7);
    }

    [Fact]
    public async Task RuntimeRole_IsBlockedWithSqlState42501_OnForbiddenDmlDdlTriggersSystemCatalogsAndSetRole()
    {
        // Ensure at least one audit log row exists before running negative SQL checks.
        await using (var ownerConn = new NpgsqlConnection(_fixture.AdminConnectionString))
        {
            await ownerConn.OpenAsync();
            await using var seedAuditCmd = ownerConn.CreateCommand();
            seedAuditCmd.CommandText = @"
INSERT INTO audit.audit_logs (id, tenant_id, entity_type, entity_id, action, details, created_at)
VALUES (@id, @tenantId, 'System', @entityId, 'RoleSecurityProbeSeeded', NULL, @ts);";
            var id = Guid.NewGuid();
            seedAuditCmd.Parameters.AddWithValue("@id", id);
            seedAuditCmd.Parameters.AddWithValue("@tenantId", Guid.NewGuid());
            seedAuditCmd.Parameters.AddWithValue("@entityId", id.ToString());
            seedAuditCmd.Parameters.AddWithValue("@ts", DateTimeOffset.UtcNow);
            await seedAuditCmd.ExecuteNonQueryAsync();
        }

        await using var runtimeConn = new NpgsqlConnection(_fixture.RuntimeConnectionString);
        await runtimeConn.OpenAsync();

        var forbiddenStatements = new (string Label, string Sql)[]
        {
            ("UPDATE audit.audit_logs (all rows)", "UPDATE audit.audit_logs SET details = 'tampered';"),
            ("UPDATE audit.audit_logs (WHERE false)", "UPDATE audit.audit_logs SET details = 'tampered' WHERE false;"),
            ("DELETE audit.audit_logs", "DELETE FROM audit.audit_logs;"),
            ("TRUNCATE audit.audit_logs", "TRUNCATE TABLE audit.audit_logs;"),
            ("INSERT audit.audit_chain_heads", $"INSERT INTO audit.audit_chain_heads (tenant_id, last_sequence_number, last_entry_hash) VALUES ('{Guid.NewGuid()}', 1, '{new string('0', 64)}');"),
            ("UPDATE audit.audit_chain_heads", "UPDATE audit.audit_chain_heads SET last_sequence_number = 999;"),
            ("DELETE audit.audit_chain_heads", "DELETE FROM audit.audit_chain_heads;"),
            ("TRUNCATE audit.audit_chain_heads", "TRUNCATE TABLE audit.audit_chain_heads;"),
            ("DELETE invoicing.invoices", "DELETE FROM invoicing.invoices;"),
            ("INSERT identity.users", $"INSERT INTO identity.users (id, tenant_id, email, password_hash, role, failed_attempt_count, created_at, is_active) VALUES ('{Guid.NewGuid()}', '{Guid.NewGuid()}', 'rogue@evil.tn', 'h', 'Admin', 0, now(), true);"),
            ("DELETE identity.users", "DELETE FROM identity.users;"),
            ("INSERT taxation.vat_rates", $"INSERT INTO taxation.vat_rates (id, rate, category, effective_from) VALUES ('{Guid.NewGuid()}', 0.9900, 'ROGUE', '2026-01-01');"),
            ("SELECT invoicing.__EFMigrationsHistory", "SELECT \"MigrationId\" FROM invoicing.\"__EFMigrationsHistory\";"),
            ("SELECT audit.__EFMigrationsHistory", "SELECT \"MigrationId\" FROM audit.\"__EFMigrationsHistory\";"),
            ("DISABLE TRIGGER on audit.audit_logs", "ALTER TABLE audit.audit_logs DISABLE TRIGGER trg_audit_logs_append_only;"),
            ("DISABLE TRIGGER on invoicing.invoices", "ALTER TABLE invoicing.invoices DISABLE TRIGGER ALL;"),
            ("DROP TABLE audit.audit_logs", "DROP TABLE audit.audit_logs;"),
            ("ALTER TABLE audit.audit_logs", "ALTER TABLE audit.audit_logs ADD COLUMN rogue text;"),
            ("CREATE TABLE in audit", "CREATE TABLE audit.rogue_tbl (id int);"),
            ("CREATE TABLE in invoicing", "CREATE TABLE invoicing.rogue_tbl (id int);"),
            ("CREATE TABLE in public", "CREATE TABLE public.rogue_tbl (id int);"),
            ("CREATE SCHEMA", "CREATE SCHEMA rogue_schema;"),
            ("CREATE TEMP TABLE", "CREATE TEMP TABLE rogue_temp (id int);"),
            ("SELECT pg_authid", "SELECT rolname, rolpassword FROM pg_authid;"),
            ("SET ROLE owner", "SET ROLE postgres;")
        };

        foreach (var (label, sql) in forbiddenStatements)
        {
            await using var cmd = runtimeConn.CreateCommand();
            cmd.CommandText = sql;

            var ex = await Assert.ThrowsAsync<PostgresException>(async () => await cmd.ExecuteNonQueryAsync());
            Assert.True(
                string.Equals(ex.SqlState, PostgresErrorCodes.InsufficientPrivilege, StringComparison.Ordinal),
                $"Expected SQLSTATE 42501 for [{label}], but got {ex.SqlState} ({ex.MessageText}).");
        }
    }

    [Fact]
    public async Task DatabaseMigrationCli_CleanDatabase_MigratesReconcilesLeastPrivilegeSeedsDevUsers_AndSuppressesMigrationsHistory42P01Noise()
    {
        var dbName = $"partc_cli_mig_{Guid.NewGuid():N}";
        var adminBaseCsb = new NpgsqlConnectionStringBuilder(_fixture.AdminConnectionString);
        var freshOwnerCsb = new NpgsqlConnectionStringBuilder(_fixture.AdminConnectionString) { Database = dbName };

        await using (var createConn = new NpgsqlConnection(adminBaseCsb.ConnectionString))
        {
            await createConn.OpenAsync();
            await using var createCmd = createConn.CreateCommand();
            createCmd.CommandText = $"CREATE DATABASE \"{dbName}\";";
            await createCmd.ExecuteNonQueryAsync();
        }

        try
        {
            var freshRuntimeRole = $"rt_cli_{Guid.NewGuid():N}"[..20];
            var freshRuntimePwd = $"CliRtP@ss_{Guid.NewGuid():N}!";
            var sink = new CapturingSink();

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Migrations"] = freshOwnerCsb.ConnectionString,
                    ["APPLY_MIGRATIONS"] = "true",
                    ["SEED_DEV_USERS"] = "true",
                    ["DEV_SEED_PASSWORD"] = "DevSeedCliP@ss#2026!",
                    ["RUNTIME_DB_USER"] = freshRuntimeRole,
                    ["RUNTIME_DB_PASSWORD"] = freshRuntimePwd
                })
                .Build();

            await using var serilogLogger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .Filter.ByExcluding(MigrationLogFilter.IsHarmlessInitialMigrationsHistoryMissingError)
                .WriteTo.Sink(sink)
                .CreateLogger();

            var env = new TestEnv(Environments.Development);
            var exitCode = await DatabaseMigrationCli.RunAsync(config, env, respectApplyFlag: true, serilogLogger);
            Assert.Equal(0, exitCode);

            Assert.Contains(
                sink.Events,
                e => e.Level == LogEventLevel.Information &&
                     e.RenderMessage(CultureInfo.InvariantCulture).Contains("Development", StringComparison.Ordinal));
            Assert.DoesNotContain(
                sink.Events,
                e => e.Level == LogEventLevel.Warning &&
                     e.RenderMessage(CultureInfo.InvariantCulture).Contains("SEED_DEV_USERS=true ignored", StringComparison.Ordinal));

            // Harmless first-migration __EFMigrationsHistory 42P01 errors must not appear as Error events.
            var historyErrors = sink.Events
                .Where(e => e.Level == LogEventLevel.Error &&
                            e.RenderMessage(CultureInfo.InvariantCulture).Contains("__EFMigrationsHistory", StringComparison.Ordinal))
                .Select(e =>
                    $"SC={e.Properties.GetValueOrDefault("SourceContext")} | " +
                    $"EID={e.Properties.GetValueOrDefault("EventId")} | " +
                    $"Ex={e.Exception?.GetType().Name} | " +
                    $"Msg={e.RenderMessage(CultureInfo.InvariantCulture)}")
                .ToList();
            Assert.True(historyErrors.Count == 0, string.Join(" || ", historyErrors));

            // Idempotent second run must also return 0 cleanly.
            var secondExit = await DatabaseMigrationCli.RunAsync(config, env, respectApplyFlag: true, serilogLogger);
            Assert.Equal(0, secondExit);

            var freshRuntimeCsb = new NpgsqlConnectionStringBuilder(freshOwnerCsb.ConnectionString)
            {
                Username = freshRuntimeRole,
                Password = freshRuntimePwd
            };
            await using var rtConn = new NpgsqlConnection(freshRuntimeCsb.ConnectionString);
            await rtConn.OpenAsync();
            await using var checkCmd = rtConn.CreateCommand();
            checkCmd.CommandText = "SELECT COUNT(*) FROM identity.users WHERE email = 'admin@tunisia-einvoicing.local';";
            var seededAdmins = Convert.ToInt64(await checkCmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture);
            Assert.Equal(1, seededAdmins);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var dropConn = new NpgsqlConnection(adminBaseCsb.ConnectionString);
            await dropConn.OpenAsync();
            await using var dropCmd = dropConn.CreateCommand();
            dropCmd.CommandText = $"DROP DATABASE IF EXISTS \"{dbName}\" WITH (FORCE);";
            await dropCmd.ExecuteNonQueryAsync();
        }
    }

    [Fact]
    public async Task DatabaseMigrationCli_NonDevelopmentWithSeedDevUsersTrue_LogsWarningAndSeedsNothing()
    {
        var dbName = $"partc_cli_prod_{Guid.NewGuid():N}";
        var adminBaseCsb = new NpgsqlConnectionStringBuilder(_fixture.AdminConnectionString);
        var freshOwnerCsb = new NpgsqlConnectionStringBuilder(_fixture.AdminConnectionString) { Database = dbName };

        await using (var createConn = new NpgsqlConnection(adminBaseCsb.ConnectionString))
        {
            await createConn.OpenAsync();
            await using var createCmd = createConn.CreateCommand();
            createCmd.CommandText = $"CREATE DATABASE \"{dbName}\";";
            await createCmd.ExecuteNonQueryAsync();
        }

        try
        {
            var freshRuntimeRole = $"rt_cli_{Guid.NewGuid():N}"[..20];
            var freshRuntimePwd = $"CliRtP@ss_{Guid.NewGuid():N}!";
            var sink = new CapturingSink();

            var config = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["ConnectionStrings:Migrations"] = freshOwnerCsb.ConnectionString,
                    ["APPLY_MIGRATIONS"] = "true",
                    ["SEED_DEV_USERS"] = "true",
                    ["DEV_SEED_PASSWORD"] = "DevSeedCliP@ss#2026!",
                    ["RUNTIME_DB_USER"] = freshRuntimeRole,
                    ["RUNTIME_DB_PASSWORD"] = freshRuntimePwd
                })
                .Build();

            await using var serilogLogger = new LoggerConfiguration()
                .MinimumLevel.Information()
                .Filter.ByExcluding(MigrationLogFilter.IsHarmlessInitialMigrationsHistoryMissingError)
                .WriteTo.Sink(sink)
                .CreateLogger();

            var env = new TestEnv(Environments.Production);
            var exitCode = await DatabaseMigrationCli.RunAsync(config, env, respectApplyFlag: true, serilogLogger);
            Assert.Equal(0, exitCode);

            Assert.Contains(
                sink.Events,
                e => e.Level == LogEventLevel.Information &&
                     e.RenderMessage(CultureInfo.InvariantCulture).Contains("Production", StringComparison.Ordinal));
            Assert.Contains(
                sink.Events,
                e => e.Level == LogEventLevel.Warning &&
                     string.Equals(
                         e.RenderMessage(CultureInfo.InvariantCulture),
                         "SEED_DEV_USERS=true ignored: environment is \"Production\", dev seeding only runs in Development",
                         StringComparison.Ordinal));

            await using var ownerConn = new NpgsqlConnection(freshOwnerCsb.ConnectionString);
            await ownerConn.OpenAsync();
            await using var usersCmd = ownerConn.CreateCommand();
            usersCmd.CommandText = "SELECT COUNT(*) FROM identity.users;";
            Assert.Equal(0L, Convert.ToInt64(await usersCmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));

            await using var profileCmd = ownerConn.CreateCommand();
            profileCmd.CommandText = "SELECT COUNT(*) FROM invoicing.tenant_profiles;";
            Assert.Equal(0L, Convert.ToInt64(await profileCmd.ExecuteScalarAsync(), CultureInfo.InvariantCulture));
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var dropConn = new NpgsqlConnection(adminBaseCsb.ConnectionString);
            await dropConn.OpenAsync();
            await using var dropCmd = dropConn.CreateCommand();
            dropCmd.CommandText = $"DROP DATABASE IF EXISTS \"{dbName}\" WITH (FORCE);";
            await dropCmd.ExecuteNonQueryAsync();
        }
    }

    private sealed class CapturingSink : ILogEventSink
    {
        public List<LogEvent> Events { get; } = [];
        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    private sealed class TestEnv(string envName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = envName;
        public string ApplicationName { get; set; } = "TunisiaEInvoicing.Api.IntegrationTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
