namespace TunisiaEInvoicing.Submission.IntegrationTests;

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Testcontainers.PostgreSql;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit;
using TunisiaEInvoicing.Modules.Compliance.Teif;
using TunisiaEInvoicing.Modules.Invoicing;
using TunisiaEInvoicing.Modules.Submission;
using TunisiaEInvoicing.Modules.Taxation;
using Xunit;

public sealed class SubmissionPostgresFixture : IAsyncLifetime
{
    public const string MockApiKeyEnvVar = "SUBMISSION_TEST_MOCK_TTN_API_KEY";
    public const string MockApiKey = "submission-integration-mock-key-01";

    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:16-alpine")
        .WithDatabase("tunisia_einvoicing_submission_test")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    private string? _pinnedJwksDir;
    private readonly string _runtimePassword = $"Rt_{Guid.NewGuid():N}!";

    public string ConnectionString => _container.GetConnectionString();
    public string AdminConnectionString => _container.GetConnectionString();
    public const string RuntimeRoleName = DatabaseRuntimeRoleProvisioner.DefaultRuntimeRoleName;
    public string RuntimeConnectionString { get; private set; } = string.Empty;
    internal WebApplicationFactory<TunisiaEInvoicing.MockTtnGateway.Program> GatewayFactory { get; private set; } = null!;
    public string PinnedJwksPath { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        // Background workers MUST stay disabled in shared test factories per ADR / R7:
        // "Invoicing:Idempotency:Cleanup:Enabled" = "false"
        // "Submission:Worker:Enabled" = "false"
        await _container.StartAsync();

        var migrationServices = new ServiceCollection();
        migrationServices.AddLogging();
        var migrationConfig = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:Migrations"] = ConnectionString,
                ["Invoicing:Idempotency:Cleanup:Enabled"] = "false",
                ["Submission:Worker:Enabled"] = "false"
            })
            .Build();
        var hostEnv = new TestHostEnv("Testing");
        migrationServices.AddSingleton<IConfiguration>(migrationConfig);
        migrationServices.AddSingleton<IHostEnvironment>(hostEnv);
        migrationServices.AddInfrastructureShared(ConnectionString);
        migrationServices.AddInvoicingModule(migrationConfig);
        migrationServices.AddTaxationModule(migrationConfig);
        migrationServices.AddComplianceTeifModule(migrationConfig, hostEnv);
        migrationServices.AddAuditModule(migrationConfig);
        migrationServices.AddSubmissionModule(migrationConfig);

        await using (var sp = migrationServices.BuildServiceProvider())
        await using (var scope = sp.CreateAsyncScope())
        {
            foreach (var runner in scope.ServiceProvider.GetServices<IDbMigrationRunner>())
            {
                await runner.MigrateAsync();
            }
        }

        await DatabaseRuntimeRoleProvisioner.ApplyAsync(
            AdminConnectionString,
            RuntimeRoleName,
            _runtimePassword,
            requireAllModuleSchemas: false);

        RuntimeConnectionString = new NpgsqlConnectionStringBuilder(AdminConnectionString)
        {
            Username = RuntimeRoleName,
            Password = _runtimePassword
        }.ConnectionString;

        Environment.SetEnvironmentVariable(MockApiKeyEnvVar, MockApiKey);
        GatewayFactory = new WebApplicationFactory<TunisiaEInvoicing.MockTtnGateway.Program>()
            .WithWebHostBuilder(builder =>
            {
                builder.UseEnvironment("Testing");
                builder.UseSetting("MockTtn:Auth:ApiKeyEnvironmentVariable", MockApiKeyEnvVar);
                builder.UseSetting("MockTtn:Delay:AmbiguousTimeoutMilliseconds", "4000");
                builder.UseSetting("Invoicing:Idempotency:Cleanup:Enabled", "false");
                builder.UseSetting("Submission:Worker:Enabled", "false");
            });

        var client = GatewayFactory.CreateClient();
        var jwksJson = await client.GetStringAsync("/mock-ttn/v0/keys");

        _pinnedJwksDir = Path.Combine(Path.GetTempPath(), $"submission-test-jwks-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_pinnedJwksDir);
        PinnedJwksPath = Path.Combine(_pinnedJwksDir, "gateway-jwks.json");
        await File.WriteAllTextAsync(PinnedJwksPath, jwksJson);
    }

    public async Task DisposeAsync()
    {
        GatewayFactory?.Dispose();
        Environment.SetEnvironmentVariable(MockApiKeyEnvVar, null);

        if (_pinnedJwksDir is not null && Directory.Exists(_pinnedJwksDir))
        {
            Directory.Delete(_pinnedJwksDir, recursive: true);
        }

        await _container.DisposeAsync();
    }

    internal ServiceProvider BuildServiceProvider(
        MutableTestTimeProvider clock,
        Action<IServiceCollection>? configureOverrides = null,
        Func<DelegatingHandler>? gatewayHandlerFactory = null,
        int attemptTimeoutMs = 10_000,
        int maxAttempts = 6,
        double jitterSample = 1.0,
        ISubmissionWorkerHooks? workerHooks = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();

        var configDict = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Runtime"] = RuntimeConnectionString,
            ["Invoicing:Idempotency:Cleanup:Enabled"] = "false",
            ["Submission:Worker:Enabled"] = "false",
            ["Submission:Worker:MaxAttempts"] = maxAttempts.ToString(CultureInfo.InvariantCulture),
            ["Submission:Worker:BackoffBase"] = "00:00:05",
            ["Submission:Worker:BackoffMax"] = "00:15:00",
            ["Submission:Worker:LeaseDuration"] = "00:02:00",
            ["Submission:Gateway:BaseUrl"] = "https://mock-ttn.test",
            ["Submission:Gateway:ApiKeyEnvironmentVariable"] = MockApiKeyEnvVar,
            ["Submission:Gateway:AttemptTimeout"] = TimeSpan.FromMilliseconds(attemptTimeoutMs).ToString(),
            ["Submission:Gateway:Receipt:PublicKeyPath"] = PinnedJwksPath
        };

        var config = new ConfigurationBuilder().AddInMemoryCollection(configDict).Build();
        var hostEnv = new TestHostEnv("Testing");

        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<IHostEnvironment>(hostEnv);

        services.AddInfrastructureShared(RuntimeConnectionString);
        services.RemoveAll<ISystemClock>();
        services.AddSingleton<ISystemClock>(new TimeProviderSystemClock(clock));
        services.RemoveAll<TimeProvider>();
        services.AddSingleton<TimeProvider>(clock);

        services.AddInvoicingModule(config);
        services.AddTaxationModule(config);
        services.AddComplianceTeifModule(config, hostEnv);
        services.AddAuditModule(config);
        services.AddSubmissionModule(config);

        services.RemoveAll<ISubmissionRandom>();
        services.AddSingleton<ISubmissionRandom>(new FixedRandom(jitterSample));

        services.AddHttpClient<IMockTtnGatewayClient, MockTtnGatewayClient>(client =>
        {
            client.BaseAddress = new Uri("https://mock-ttn.test");
            client.Timeout = TimeSpan.FromMilliseconds(attemptTimeoutMs);
        })
        .ConfigurePrimaryHttpMessageHandler(() =>
        {
            var serverHandler = GatewayFactory.Server.CreateHandler();
            if (gatewayHandlerFactory is null)
            {
                return serverHandler;
            }

            var wrapper = gatewayHandlerFactory();
            wrapper.InnerHandler = serverHandler;
            return wrapper;
        });

        if (workerHooks is not null)
        {
            services.RemoveAll<ISubmissionWorkerHooks>();
            services.AddSingleton(workerHooks);
        }

        configureOverrides?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private sealed class TestHostEnv(string envName) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = envName;
        public string ApplicationName { get; set; } = "TunisiaEInvoicing.Tests";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private sealed class TimeProviderSystemClock(TimeProvider tp) : ISystemClock
    {
        public DateTimeOffset UtcNow => tp.GetUtcNow();
    }

    private sealed class FixedRandom(double value) : ISubmissionRandom
    {
        public double NextDouble() => value;
    }
}

internal sealed class MutableTestTimeProvider(DateTimeOffset initialUtc) : TimeProvider
{
    // Truncate to whole milliseconds so PostgreSQL timestamptz (microsecond resolution) round-trips without 100ns tick drift.
    private DateTimeOffset _utcNow = new(
        initialUtc.UtcTicks - (initialUtc.UtcTicks % TimeSpan.TicksPerMillisecond),
        TimeSpan.Zero);

    public override DateTimeOffset GetUtcNow() => _utcNow;
    public void AdvanceBy(TimeSpan delta) => _utcNow = _utcNow.Add(delta);
}

[CollectionDefinition(Name)]
public sealed class SubmissionPostgresDatabaseTestDefinition : ICollectionFixture<SubmissionPostgresFixture>
{
    public const string Name = "SubmissionPostgresDatabaseCollection";
}
