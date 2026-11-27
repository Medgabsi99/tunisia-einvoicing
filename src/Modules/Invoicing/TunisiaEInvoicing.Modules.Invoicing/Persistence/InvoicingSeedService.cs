namespace TunisiaEInvoicing.Modules.Invoicing.Persistence;

using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TunisiaEInvoicing.Infrastructure.Shared;

/// <summary>
/// Idempotently seeds the default Development supplier profile when SEED_DEV_USERS=true (ADR 0006 Part B).
/// </summary>
internal sealed class InvoicingSeedService : IDevDataSeeder
{
    private static readonly Action<ILogger, Guid, Exception?> LogDevProfileSeeded =
        LoggerMessage.Define<Guid>(
            LogLevel.Information,
            new EventId(213, "DevTenantProfileSeeded"),
            "Seeded default development tenant supplier profile for tenant {TenantId}.");

    private readonly InvoicingDbContext _dbContext;
    private readonly ISystemClock _clock;
    private readonly IHostEnvironment _environment;
    private readonly IConfiguration _configuration;
    private readonly ILogger<InvoicingSeedService> _logger;

    public InvoicingSeedService(
        InvoicingDbContext dbContext,
        ISystemClock clock,
        IHostEnvironment environment,
        IConfiguration configuration,
        ILogger<InvoicingSeedService> logger)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _environment = environment ?? throw new ArgumentNullException(nameof(environment));
        _configuration = configuration ?? throw new ArgumentNullException(nameof(configuration));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task SeedAsync(CancellationToken cancellationToken = default)
    {
        if (!_environment.IsDevelopment())
        {
            return;
        }

        var shouldSeed = string.Equals(_configuration["SEED_DEV_USERS"], "true", StringComparison.OrdinalIgnoreCase);
        if (!shouldSeed)
        {
            return;
        }

        var defaultTenantId = DevTenantContext.DefaultTenantId;
        var exists = await _dbContext.TenantProfiles
            .AsNoTracking()
            .AnyAsync(p => p.TenantId == defaultTenantId, cancellationToken);

        if (exists)
        {
            return;
        }

        var now = _clock.UtcNow;
        var profile = new TenantProfile(
            defaultTenantId,
            "Tunisia E-Invoicing Dev Supplier SARL",
            "1234567/A/A/M/000",
            "10 Avenue Habib Bourguiba, Tunis 1000",
            now);

        _dbContext.TenantProfiles.Add(profile);
        await _dbContext.SaveChangesAsync(cancellationToken);

        LogDevProfileSeeded(_logger, defaultTenantId.Value, null);
    }
}
