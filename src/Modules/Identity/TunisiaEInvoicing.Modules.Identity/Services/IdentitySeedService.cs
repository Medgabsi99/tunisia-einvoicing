namespace TunisiaEInvoicing.Modules.Identity.Services;

using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Domain;
using TunisiaEInvoicing.Modules.Identity.Persistence;

internal sealed class IdentitySeedService : IDevDataSeeder
{
    private static readonly Action<ILogger, Exception?> LogMissingSeedPassword =
        LoggerMessage.Define(LogLevel.Warning, new EventId(201, "MissingSeedPassword"), "SEED_DEV_USERS is true, but DEV_SEED_PASSWORD is not set. Skipping dev user seeding.");

    private static readonly Action<ILogger, string, UserRole, Guid, Exception?> LogSeededUser =
        LoggerMessage.Define<string, UserRole, Guid>(LogLevel.Information, new EventId(202, "SeededUser"), "Seeded dev user '{Email}' with role '{Role}' for tenant '{TenantId}'.");

    private readonly IdentityDbContext _dbContext;
    private readonly IPasswordHasher<User> _passwordHasher;
    private readonly IHostEnvironment _environment;
    private readonly IConfiguration _configuration;
    private readonly ILogger<IdentitySeedService> _logger;

    public IdentitySeedService(
        IdentityDbContext dbContext,
        IPasswordHasher<User> passwordHasher,
        IHostEnvironment environment,
        IConfiguration configuration,
        ILogger<IdentitySeedService> logger)
    {
        _dbContext = dbContext;
        _passwordHasher = passwordHasher;
        _environment = environment;
        _configuration = configuration;
        _logger = logger;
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

        var devPassword = _configuration["DEV_SEED_PASSWORD"]
            ?? Environment.GetEnvironmentVariable("DEV_SEED_PASSWORD");

        if (string.IsNullOrWhiteSpace(devPassword))
        {
            LogMissingSeedPassword(_logger, null);
            return;
        }

        PasswordPolicy.Validate(devPassword);

        var defaultTenantId = DevTenantContext.DefaultTenantId;
        var now = DateTimeOffset.UtcNow;

        var devUsers = new (string Email, UserRole Role)[]
        {
            ("admin@tunisia-einvoicing.local", UserRole.Admin),
            ("accountant@tunisia-einvoicing.local", UserRole.Accountant),
            ("auditor@tunisia-einvoicing.local", UserRole.Auditor)
        };

        var connection = _dbContext.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        foreach (var (email, role) in devUsers)
        {
            var normalizedEmail = User.NormalizeEmail(email);

            // Raw SQL check: checks global email existence independent of EF Core tenant query filter
            await using var cmd = connection.CreateCommand();
            cmd.Transaction = _dbContext.Database.CurrentTransaction?.GetDbTransaction();
            cmd.CommandText = "SELECT EXISTS(SELECT 1 FROM identity.users WHERE email = @email);";
            var pEmail = cmd.CreateParameter();
            pEmail.ParameterName = "email";
            pEmail.Value = normalizedEmail;
            cmd.Parameters.Add(pEmail);

            var exists = (bool)(await cmd.ExecuteScalarAsync(cancellationToken))!;

            if (!exists)
            {
                var user = new User(Guid.NewGuid(), defaultTenantId, normalizedEmail, "temporary_hash", role, now);
                var hash = _passwordHasher.HashPassword(user, devPassword);
                user.SetPassword(hash);
                _dbContext.Users.Add(user);
                LogSeededUser(_logger, normalizedEmail, role, defaultTenantId.Value, null);
            }
        }

        await _dbContext.SaveChangesAsync(cancellationToken);
    }
}
