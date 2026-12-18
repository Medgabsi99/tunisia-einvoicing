namespace TunisiaEInvoicing.Api.UnitTests;

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Npgsql;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Parsing;
using TunisiaEInvoicing.Api.Logging;
using TunisiaEInvoicing.Api.Persistence;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using Xunit;

public sealed class StartupAndEnvironmentGuardTests
{
    private sealed class CapturingLogSink : ILogEventSink
    {
        public ConcurrentBag<LogEvent> Events { get; } = new();

        public void Emit(LogEvent logEvent) => Events.Add(logEvent);
    }

    [Theory]
    [InlineData("Production")]
    [InlineData("Staging")]
    public void HostStartup_ProductionOrStagingWithoutSigningKey_FailsAtStartupBeforeServingRequests(string envName)
    {
        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseEnvironment(envName);
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", string.Empty);
        });

        // Accessing factory.Server / CreateClient forces host startup before any HTTP request is dispatched.
        var ex = Assert.Throws<InvalidOperationException>(() => _ = factory.Server);
        Assert.Contains("JWT signing key material is missing", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public async Task HostStartup_DevelopmentOrTestingWithoutSigningKey_StartsWithEphemeralKeyAndLogsWarning(string envName)
    {
        var sink = new CapturingLogSink();
        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseEnvironment(envName);
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", string.Empty);
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<ILogEventSink>(sink);
            });
        });

        var client = factory.CreateClient();
        var liveResponse = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, liveResponse.StatusCode);

        Assert.Contains(
            sink.Events,
            e => e.Level == LogEventLevel.Warning
                 && e.RenderMessage(CultureInfo.InvariantCulture).Contains("ephemeral in-memory RSA key", StringComparison.OrdinalIgnoreCase)
                 && e.RenderMessage(CultureInfo.InvariantCulture).Contains(envName, StringComparison.Ordinal));
    }

    public static IEnumerable<object[]> AllVerificationRoutes()
    {
        yield return ["POST", "/api/v1/verification/permissions/invoice-create"];
        yield return ["POST", "/api/v1/verification/permissions/invoice-issue"];
        yield return ["GET", "/api/v1/verification/permissions/invoice-read"];
        yield return ["GET", "/api/v1/verification/permissions/audit-read"];
        yield return ["GET", "/api/v1/verification/permissions/user-manage"];
        yield return ["GET", "/api/v1/verification/no-policy"];
        yield return ["GET", "/api/v1/verification/tenant-echo"];
        yield return ["POST", "/api/v1/verification/tenant-echo"];
        yield return ["GET", $"/api/v1/verification/users/{Guid.NewGuid()}"];
        yield return ["POST", $"/api/v1/verification/users/{Guid.NewGuid()}/deactivate"];
    }

    [Theory]
    [MemberData(nameof(AllVerificationRoutes))]
    public async Task ProductionEnvironment_EveryVerificationRoute_Returns404EvenWithValidAdminToken(string method, string route)
    {
        using var rsa = RSA.Create(2048);
        var privateKeyPem = rsa.ExportRSAPrivateKeyPem();

        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", privateKeyPem);
        });

        string adminToken;
        using (var scope = factory.Services.CreateScope())
        {
            var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
            var admin = new UserDto(Guid.NewGuid(), Guid.NewGuid(), "prod-admin@tunisia.tn", UserRole.Admin, true, DateTimeOffset.UtcNow);
            adminToken = tokenService.GenerateAccessToken(admin, Guid.NewGuid(), DateTimeOffset.UtcNow);
        }

        var client = factory.CreateClient();

        // 1. Authenticated Admin request must return 404 (not mapped in Production)
        using var authReq = new HttpRequestMessage(new HttpMethod(method), route);
        authReq.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        if (method == "POST")
        {
            authReq.Content = JsonContent.Create(new { payload = "probe" });
        }
        var authResp = await client.SendAsync(authReq);
        Assert.Equal(HttpStatusCode.NotFound, authResp.StatusCode);

        // 2. Anonymous request hits FallbackPolicy default-deny (401) rather than leaking route 404s
        using var anonReq = new HttpRequestMessage(new HttpMethod(method), route);
        if (method == "POST")
        {
            anonReq.Content = JsonContent.Create(new { payload = "probe" });
        }
        var anonResp = await client.SendAsync(anonReq);
        Assert.Equal(HttpStatusCode.Unauthorized, anonResp.StatusCode);
    }

    [Fact]
    public async Task ProductionEnvironment_AuthMeEndpoint_RemainsActive()
    {
        using var rsa = RSA.Create(2048);
        var privateKeyPem = rsa.ExportRSAPrivateKeyPem();

        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", privateKeyPem);
        });

        var tenantId = Guid.NewGuid();
        string token;
        using (var scope = factory.Services.CreateScope())
        {
            var tokenService = scope.ServiceProvider.GetRequiredService<ITokenService>();
            var user = new UserDto(Guid.NewGuid(), tenantId, "prod-user@tunisia.tn", UserRole.Auditor, true, DateTimeOffset.UtcNow);
            token = tokenService.GenerateAccessToken(user, Guid.NewGuid(), DateTimeOffset.UtcNow);
        }

        var client = factory.CreateClient();

        var unauthResp = await client.GetAsync("/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.Unauthorized, unauthResp.StatusCode);

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        var authResp = await client.GetAsync("/api/v1/auth/me");
        Assert.Equal(HttpStatusCode.OK, authResp.StatusCode);
    }

    [Fact]
    public void ProductionHost_JwtBearerOptions_EnforcesLifetimeValidationWithoutOverride()
    {
        using var rsa = RSA.Create(2048);
        var privateKeyPem = rsa.ExportRSAPrivateKeyPem();

        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", privateKeyPem);
        });

        var options = factory.Services
            .GetRequiredService<IOptionsMonitor<JwtBearerOptions>>()
            .Get(JwtBearerDefaults.AuthenticationScheme);

        Assert.True(options.TokenValidationParameters.ValidateLifetime);
        Assert.True(options.TokenValidationParameters.RequireExpirationTime);
        Assert.Null(options.TokenValidationParameters.LifetimeValidator);
        Assert.True(options.TimeProvider is null || ReferenceEquals(options.TimeProvider, TimeProvider.System));
    }

    [Fact]
    public void ProductionHost_DoesNotResolveDevelopmentSelfSignedKeyProvider_AndFailsClosedOnMissingPfx()
    {
        using var rsa = RSA.Create(2048);
        var privateKeyPem = rsa.ExportRSAPrivateKeyPem();

        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", privateKeyPem);
        });

        var providers = factory.Services
            .GetServices<TunisiaEInvoicing.Modules.Compliance.Teif.Contracts.ISigningKeyProvider>()
            .ToList();

        Assert.Single(providers);
        Assert.Equal("ConfiguredPfxKeyProvider", providers[0].GetType().Name);
        Assert.DoesNotContain(providers, p => p.GetType().Name.Contains("DevelopmentSelfSigned", StringComparison.Ordinal));

        var ex = Assert.Throws<TunisiaEInvoicing.Modules.Compliance.Teif.Contracts.SigningKeyUnavailableException>(
            () => providers[0].GetSigningKey(Guid.NewGuid()));
        Assert.Equal("signing.key_unavailable", ex.Code);
    }

    [Fact]
    public void HostStartup_ProductionWithSubmissionWorkerEnabledAndHttpGatewayUrl_FailsAtStartupBeforeServingRequests()
    {
        using var rsa = RSA.Create(2048);
        var privateKeyPem = rsa.ExportRSAPrivateKeyPem();

        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseEnvironment("Production");
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", privateKeyPem);
            builder.UseSetting("Submission:Worker:Enabled", "true");
            builder.UseSetting("Submission:Gateway:BaseUrl", "http://mock-ttn.internal");
            builder.UseSetting("Submission:Gateway:ApiKeyEnvironmentVariable", "MOCK_TTN_API_KEY");
            builder.UseSetting("Submission:Gateway:Receipt:PinnedPublicKeyPems:k1", "-----BEGIN PUBLIC KEY-----\nMIIBIjANBg==\n-----END PUBLIC KEY-----");
        });

        var ex = Assert.Throws<OptionsValidationException>(() => _ = factory.Server);
        Assert.Contains("must use https outside Development/Testing", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    [InlineData("Production")]
    public async Task HostStartup_AllEnvironments_DefaultSubmissionWorkerIsDisabledAndStartsCleanlyWithoutGatewayEnvVars(string envName)
    {
        using var rsa = RSA.Create(2048);
        var privateKeyPem = rsa.ExportRSAPrivateKeyPem();

        using var factory = ApiUnitTestFactory.CreateWithUnconfiguredSubmissionDefaults(builder =>
        {
            builder.UseEnvironment(envName);
            if (string.Equals(envName, "Production", StringComparison.Ordinal))
            {
                builder.UseSetting("Identity:Jwt:PrivateKeyPem", privateKeyPem);
            }
        });

        using var client = factory.CreateClient();
        var cfg = factory.Services.GetRequiredService<Microsoft.Extensions.Configuration.IConfiguration>();
        Assert.Null(cfg["Submission:Worker:Enabled"]);
        var health = await client.GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, health.StatusCode);
    }

    [Theory]
    [InlineData("Development", "http://localhost:5100", true)]
    [InlineData("Testing", "http://localhost:5100", false)]
    [InlineData("Production", "https://mock-ttn.internal", false)]
    public async Task HostStartup_SubmissionWorkerEnabled_AllEnvironments_FailOnMissingUrlKeyOrReceipt_AndSucceedWhenConfigured(
        string envName,
        string validBaseUrl,
        bool allowDevFetch)
    {
        using var jwtRsa = RSA.Create(2048);
        var jwtPem = jwtRsa.ExportRSAPrivateKeyPem();
        using var receiptRsa = RSA.Create(3072);
        var receiptPem = receiptRsa.ExportSubjectPublicKeyInfoPem();

        void ApplyBaseHostSettings(IWebHostBuilder builder)
        {
            builder.UseEnvironment(envName);
            if (string.Equals(envName, "Production", StringComparison.Ordinal))
            {
                builder.UseSetting("Identity:Jwt:PrivateKeyPem", jwtPem);
            }
        }

        var uniqueEnvVar = $"TEST_MOCK_TTN_KEY_{Guid.NewGuid():N}";

        // 1. Missing BaseUrl -> fails startup
        using (var missingUrlFactory = ApiUnitTestFactory.Create(builder =>
        {
            ApplyBaseHostSettings(builder);
            Environment.SetEnvironmentVariable(uniqueEnvVar, "test-secret");
            builder.UseSetting("Submission:Worker:Enabled", "true");
            builder.UseSetting("Submission:Gateway:ApiKeyEnvironmentVariable", uniqueEnvVar);
            builder.UseSetting("Submission:Gateway:Receipt:PinnedPublicKeyPems:k1", receiptPem);
        }))
        {
            try
            {
                var ex = Assert.Throws<OptionsValidationException>(() => _ = missingUrlFactory.Server);
                Assert.Contains("Submission:Gateway:BaseUrl is required", ex.Message, StringComparison.Ordinal);
            }
            finally
            {
                Environment.SetEnvironmentVariable(uniqueEnvVar, null);
            }
        }

        // 2. Missing / unset API key env var -> fails startup without leaking secret values
        using (var missingKeyFactory = ApiUnitTestFactory.Create(builder =>
        {
            ApplyBaseHostSettings(builder);
            builder.UseSetting("Submission:Worker:Enabled", "true");
            builder.UseSetting("Submission:Gateway:BaseUrl", validBaseUrl);
            builder.UseSetting("Submission:Gateway:ApiKeyEnvironmentVariable", $"UNSET_KEY_{Guid.NewGuid():N}");
            builder.UseSetting("Submission:Gateway:Receipt:PinnedPublicKeyPems:k1", receiptPem);
        }))
        {
            var ex = Assert.Throws<OptionsValidationException>(() => _ = missingKeyFactory.Server);
            Assert.Contains("ApiKeyEnvironmentVariable", ex.Message, StringComparison.Ordinal);
        }

        // 3. Missing receipt public key / pinning -> fails startup
        Environment.SetEnvironmentVariable(uniqueEnvVar, "test-secret");
        try
        {
            using (var missingReceiptFactory = ApiUnitTestFactory.Create(builder =>
            {
                ApplyBaseHostSettings(builder);
                builder.UseSetting("Submission:Worker:Enabled", "true");
                builder.UseSetting("Submission:Gateway:BaseUrl", validBaseUrl);
                builder.UseSetting("Submission:Gateway:ApiKeyEnvironmentVariable", uniqueEnvVar);
            }))
            {
                var ex = Assert.Throws<OptionsValidationException>(() => _ = missingReceiptFactory.Server);
                Assert.Contains("pinned gateway public keys", ex.Message, StringComparison.Ordinal);
            }

            // 4. Valid per-environment config -> host starts cleanly
            using var validFactory = ApiUnitTestFactory.Create(builder =>
            {
                ApplyBaseHostSettings(builder);
                builder.UseSetting("Submission:Worker:Enabled", "true");
                builder.UseSetting("Submission:Gateway:BaseUrl", validBaseUrl);
                builder.UseSetting("Submission:Gateway:ApiKeyEnvironmentVariable", uniqueEnvVar);
                if (allowDevFetch)
                {
                    builder.UseSetting("Submission:Gateway:Receipt:FetchKeysFromGatewayInDevelopment", "true");
                }
                else
                {
                    builder.UseSetting("Submission:Gateway:Receipt:PinnedPublicKeyPems:k1", receiptPem);
                }
            });

            using var client = validFactory.CreateClient();
            var health = await client.GetAsync("/health/live");
            Assert.Equal(HttpStatusCode.OK, health.StatusCode);
        }
        finally
        {
            Environment.SetEnvironmentVariable(uniqueEnvVar, null);
        }
    }

    [Fact]
    public void HostStartup_TestingWithFetchKeysFromGatewayInDevelopment_FailsAtStartup()
    {
        var uniqueEnvVar = $"TEST_MOCK_TTN_KEY_{Guid.NewGuid():N}";
        Environment.SetEnvironmentVariable(uniqueEnvVar, "test-secret");
        try
        {
            using var factory = ApiUnitTestFactory.Create(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.UseSetting("Submission:Worker:Enabled", "true");
                builder.UseSetting("Submission:Gateway:BaseUrl", "http://localhost:5100");
                builder.UseSetting("Submission:Gateway:ApiKeyEnvironmentVariable", uniqueEnvVar);
                builder.UseSetting("Submission:Gateway:Receipt:FetchKeysFromGatewayInDevelopment", "true");
            });

            var ex = Assert.Throws<OptionsValidationException>(() => _ = factory.Server);
            Assert.Contains("FetchKeysFromGatewayInDevelopment is permitted only in Development", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            Environment.SetEnvironmentVariable(uniqueEnvVar, null);
        }
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    public void DevelopmentOrTestingHost_ResolvesDevelopmentSelfSignedKeyProvider(string envName)
    {
        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseEnvironment(envName);
            builder.UseSetting("Identity:Jwt:PrivateKeyPem", string.Empty);
        });

        var provider = factory.Services.GetRequiredService<TunisiaEInvoicing.Modules.Compliance.Teif.Contracts.ISigningKeyProvider>();
        Assert.Equal("DevelopmentSelfSignedKeyProvider", provider.GetType().Name);
    }

    [Fact]
    public void AppsettingsFiles_MustNotContainPassword_PfxPassword_OrPrivateKeySettings()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "TunisiaEInvoicing.sln")))
        {
            dir = dir.Parent;
        }

        Assert.NotNull(dir);
        var srcRoot = Path.Combine(dir!.FullName, "src");
        var appsettingsFiles = Directory.GetFiles(srcRoot, "appsettings*.json", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
                     && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase))
            .ToList();

        Assert.NotEmpty(appsettingsFiles);

        var violations = new List<string>();
        foreach (var file in appsettingsFiles)
        {
            var json = File.ReadAllText(file);
            violations.AddRange(FindForbiddenSecretJsonKeys(Path.GetRelativePath(dir.FullName, file), json));
        }

        Assert.Empty(violations);

        // Non-vacuity proof: scanner catches forbidden key names
        var badSample = """{"Signing":{"Keys":{"1111":{"PfxPassword":"secret","Password":"x","PrivateKey":"k"}}},"Submission":{"Gateway":{"ApiKey":"raw-secret"}}}""";
        Assert.Equal(4, FindForbiddenSecretJsonKeys("sample.json", badSample).Count);
    }

    private static List<string> FindForbiddenSecretJsonKeys(string fileLabel, string jsonText)
    {
        var violations = new List<string>();
        using var doc = System.Text.Json.JsonDocument.Parse(jsonText);

        void Walk(System.Text.Json.JsonElement el, string path)
        {
            if (el.ValueKind == System.Text.Json.JsonValueKind.Object)
            {
                foreach (var prop in el.EnumerateObject())
                {
                    var childPath = string.IsNullOrEmpty(path) ? prop.Name : $"{path}:{prop.Name}";
                    if (prop.Name.Contains("Password", StringComparison.OrdinalIgnoreCase) ||
                        prop.Name.Contains("PrivateKey", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(prop.Name, "ApiKey", StringComparison.OrdinalIgnoreCase) ||
                        (string.Equals(childPath, "Submission:Worker:Enabled", StringComparison.OrdinalIgnoreCase) &&
                         prop.Value.ValueKind == System.Text.Json.JsonValueKind.True))
                    {
                        violations.Add($"{fileLabel}: forbidden secret-like configuration key '{childPath}'.");
                    }

                    Walk(prop.Value, childPath);
                }
            }
            else if (el.ValueKind == System.Text.Json.JsonValueKind.Array)
            {
                for (var i = 0; i < el.GetArrayLength(); i++)
                {
                    Walk(el[i], $"{path}[{i}]");
                }
            }
        }

        Walk(doc.RootElement, string.Empty);
        return violations;
    }

    [Theory]
    [InlineData("Development")]
    [InlineData("Testing")]
    [InlineData("Production")]
    public void HostStartup_MissingRuntimeConnectionString_FailsClosedEvenWhenMigrationsOrDefaultConnectionAreConfigured(string envName)
    {
        using var rsa = RSA.Create(2048);
        var privateKeyPem = rsa.ExportRSAPrivateKeyPem();

        using var factory = ApiUnitTestFactory.Create(builder =>
        {
            builder.UseEnvironment(envName);
            builder.UseSetting("ConnectionStrings:Runtime", string.Empty);
            builder.UseSetting("ConnectionStrings:Migrations", "Host=127.0.0.1;Port=5432;Database=db;Username=postgres;Password=owner;");
            builder.UseSetting("ConnectionStrings:DefaultConnection", "Host=127.0.0.1;Port=5432;Database=db;Username=postgres;Password=owner;");
            if (string.Equals(envName, "Production", StringComparison.Ordinal))
            {
                builder.UseSetting("Identity:Jwt:PrivateKeyPem", privateKeyPem);
            }
        });

        var ex = Assert.Throws<InvalidOperationException>(() => _ = factory.Server);
        Assert.Contains("ConnectionStrings:Runtime", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task DatabaseMigrationCli_MissingMigrationsConnectionString_FailsClosedEvenWhenRuntimeConnectionStringIsSet()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Runtime"] = ApiUnitTestWebApplicationFactory.DummyConnectionString,
                ["ConnectionStrings:Migrations"] = string.Empty,
                ["RUNTIME_DB_PASSWORD"] = "DummyRuntimePass#2026"
            })
            .Build();

        var env = new DummyHostEnvironment(Environments.Production);
        using var logger = new LoggerConfiguration().CreateLogger();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            DatabaseMigrationCli.RunAsync(config, env, respectApplyFlag: false, logger));

        Assert.Contains("ConnectionStrings:Migrations", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Development", null, "Development")]
    [InlineData(null, "Development", "Development")]
    [InlineData("Staging", "Development", "Staging")]
    [InlineData("Development", "Production", "Development")]
    [InlineData("Production", "Development", "Production")]
    [InlineData("Testing", "Development", "Testing")]
    [InlineData(null, null, "Production")]
    [InlineData("", "   ", "Production")]
    [InlineData("   ", "Development", "Development")]
    [InlineData("UnknownEnv", "Development", "Production")]
    public void DatabaseMigrationCli_ResolveEnvironmentName_FollowsAspNetCoreThenDotNetThenFailClosedProduction(
        string? aspNetCoreEnvironment,
        string? dotNetEnvironment,
        string expected)
    {
        var resolved = DatabaseMigrationCli.ResolveEnvironmentName(aspNetCoreEnvironment, dotNetEnvironment);
        Assert.Equal(expected, resolved);
    }

    [Fact]
    public void MigrationLogFilter_SuppressesOnlyHarmlessUndefinedMigrationsHistorySelectError()
    {
        var parser = new MessageTemplateParser();

        LogEvent BuildEfCommandError(
            PostgresException? pgEx,
            string commandText,
            string sourceContext = "Microsoft.EntityFrameworkCore.Database.Command",
            LogEventLevel level = LogEventLevel.Error)
        {
            var template = parser.Parse($"Failed executing DbCommand (0ms) []{Environment.NewLine}{{commandText}}");
            return new LogEvent(
                DateTimeOffset.UtcNow,
                level,
                pgEx,
                template,
                [
                    new LogEventProperty("SourceContext", new ScalarValue(sourceContext)),
                    new LogEventProperty("commandText", new ScalarValue(commandText)),
                    new LogEventProperty("EventId", new StructureValue(
                    [
                        new LogEventProperty("Id", new ScalarValue(20102)),
                        new LogEventProperty("Name", new ScalarValue("Microsoft.EntityFrameworkCore.Database.Command.CommandError"))
                    ]))
                ]);
        }

        // 1. EF Core CommandError on initial __EFMigrationsHistory query (Exception == null in MEL->Serilog adapter) -> suppressed
        var efInitialProbe = BuildEfCommandError(
            pgEx: null,
            commandText: "SELECT \"MigrationId\", \"ProductVersion\"\nFROM \"audit\".\"__EFMigrationsHistory\"\nORDER BY \"MigrationId\";");
        Assert.True(MigrationLogFilter.IsHarmlessInitialMigrationsHistoryMissingError(efInitialProbe));

        // 2. Harmless 42P01 exception when Exception IS populated -> suppressed
        var harmlessWithEx = BuildEfCommandError(
            new PostgresException("relation \"audit.__EFMigrationsHistory\" does not exist", "ERROR", "ERROR", PostgresErrorCodes.UndefinedTable),
            "SELECT \"MigrationId\", \"ProductVersion\" FROM \"audit\".\"__EFMigrationsHistory\" ORDER BY \"MigrationId\";");
        Assert.True(MigrationLogFilter.IsHarmlessInitialMigrationsHistoryMissingError(harmlessWithEx));

        // 3. Permission denied (42501) -> NOT suppressed
        var denied = BuildEfCommandError(
            new PostgresException("permission denied for table __EFMigrationsHistory", "ERROR", "ERROR", PostgresErrorCodes.InsufficientPrivilege),
            "SELECT \"MigrationId\", \"ProductVersion\" FROM \"audit\".\"__EFMigrationsHistory\";");
        Assert.False(MigrationLogFilter.IsHarmlessInitialMigrationsHistoryMissingError(denied));

        // 4. Business table CommandError (Exception == null) -> NOT suppressed
        var missingBusinessTable = BuildEfCommandError(
            pgEx: null,
            "SELECT id FROM \"invoicing\".\"invoices\";");
        Assert.False(MigrationLogFilter.IsHarmlessInitialMigrationsHistoryMissingError(missingBusinessTable));

        // 5. Non-SELECT failure mentioning __EFMigrationsHistory -> NOT suppressed
        var insertFailure = BuildEfCommandError(
            pgEx: null,
            "INSERT INTO \"audit\".\"__EFMigrationsHistory\" (\"MigrationId\", \"ProductVersion\") VALUES ('x', '10.0.0');");
        Assert.False(MigrationLogFilter.IsHarmlessInitialMigrationsHistoryMissingError(insertFailure));

        // 6. Unrelated SourceContext -> NOT suppressed
        var otherCategory = BuildEfCommandError(
            pgEx: null,
            "SELECT \"MigrationId\", \"ProductVersion\" FROM \"audit\".\"__EFMigrationsHistory\";",
            sourceContext: "Npgsql.Command");
        Assert.False(MigrationLogFilter.IsHarmlessInitialMigrationsHistoryMissingError(otherCategory));
    }

    private sealed class DummyHostEnvironment(string environmentName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = environmentName;
        public string ApplicationName { get; set; } = "TunisiaEInvoicing.Api.UnitTests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
