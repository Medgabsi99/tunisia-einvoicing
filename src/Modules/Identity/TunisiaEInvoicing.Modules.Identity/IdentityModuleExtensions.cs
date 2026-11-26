namespace TunisiaEInvoicing.Modules.Identity;

using System;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Domain;
using TunisiaEInvoicing.Modules.Identity.Persistence;
using TunisiaEInvoicing.Modules.Identity.Services;

public static class IdentityModuleExtensions
{
    public static IServiceCollection AddIdentityModule(this IServiceCollection services, IConfiguration? configuration = null)
    {
        services.AddScoped<IIdentityModule, IdentityModule>();

        services.AddDbContext<IdentityDbContext>((sp, options) =>
        {
            var uow = sp.GetService<IUnitOfWork>();
            if (uow is not null)
            {
                options.UseNpgsql(uow.Connection, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "identity"));
                return;
            }

            var config = sp.GetService<IConfiguration>() ?? configuration;
            var connectionString = config?.GetConnectionString("DefaultConnection")
                ?? Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
                ?? Environment.GetEnvironmentVariable("DATABASE_URL");

            if (!string.IsNullOrWhiteSpace(connectionString))
            {
                options.UseNpgsql(connectionString, n => n.MigrationsHistoryTable("__EFMigrationsHistory", "identity"));
            }
        });

        services.AddScoped<IDbMigrationRunner, IdentityMigrationRunner>();

        // Password hashing
        services.AddScoped<IPasswordHasher<User>, PasswordHasher<User>>();

        // Token service & authentication service
        services.AddSingleton<ITokenService>(sp =>
        {
            var config = sp.GetService<IConfiguration>() ?? configuration ?? new ConfigurationBuilder().Build();
            var env = sp.GetRequiredService<IHostEnvironment>();
            var logger = sp.GetRequiredService<ILogger<TokenService>>();
            return new TokenService(config, env, logger);
        });
        services.AddScoped<IAuthenticationService, AuthenticationService>();
        services.AddScoped<ITenantUserVerificationService, TenantUserVerificationService>();
        services.AddScoped<IDevDataSeeder, IdentitySeedService>();

        // Configure JwtBearer options using TokenService as the single source of truth (ADR 0005)
        services.AddSingleton<IConfigureOptions<JwtBearerOptions>, ConfigureJwtBearerOptions>();

        return services;
    }
}

internal sealed class IdentityModule : IIdentityModule
{
}
