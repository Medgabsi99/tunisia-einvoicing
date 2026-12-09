namespace TunisiaEInvoicing.Identity.UnitTests;

using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Domain;
using TunisiaEInvoicing.Modules.Identity.Persistence;
using TunisiaEInvoicing.Modules.Identity.Services;
using Xunit;

public sealed class AuthenticationServiceInputLimitTests
{
    private sealed class CountingPasswordHasher : IPasswordHasher<User>
    {
        public int CallCount { get; private set; }

        public string HashPassword(User user, string password) => "hash";

        public PasswordVerificationResult VerifyHashedPassword(User user, string hashedPassword, string providedPassword)
        {
            CallCount++;
            return PasswordVerificationResult.Failed;
        }
    }

    private sealed class DummyAuditLogWriter : IAuditLogWriter
    {
        public Task WriteAsync(AuditEntry entry, System.Threading.CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class DummyUnitOfWork : IUnitOfWork
    {
        public System.Data.Common.DbConnection Connection => throw new NotImplementedException();
        public Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction? CurrentTransaction => null;
        public Task<Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction> BeginTransactionAsync(System.Threading.CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public void Enlist(DbContext dbContext) { }
        public Task CommitAsync(System.Threading.CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task RollbackAsync(System.Threading.CancellationToken cancellationToken = default) => Task.CompletedTask;
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        public void Dispose() { }
    }

    private sealed class DummyTokenService : ITokenService
    {
        public int ExpirationSeconds => 900;
        public string GenerateAccessToken(UserDto user, Guid jti, DateTimeOffset now) => "token";
        public Task<TokenValidationResult> ValidateTokenAsync(string token, System.Threading.CancellationToken cancellationToken = default) => throw new NotImplementedException();
        public Task<System.Security.Claims.ClaimsPrincipal> ValidateTokenToPrincipalAsync(string token, System.Threading.CancellationToken cancellationToken = default) => throw new NotImplementedException();
    }

    [Theory]
    [InlineData("", "password123!")]                    // Empty email
    [InlineData("   ", "password123!")]                 // Whitespace email
    [InlineData("user@test.tn", "")]                    // Empty password
    [InlineData("user@test.tn", "   ")]                 // Whitespace password
    public async Task LoginAsync_EmptyOrWhitespaceInput_RejectsBeforeHashing_WithGeneric401(string email, string password)
    {
        var hasher = new CountingPasswordHasher();
        var options = new DbContextOptionsBuilder<IdentityDbContext>().Options;
        var service = new AuthenticationService(
            new IdentityDbContext(options),
            new DummyUnitOfWork(),
            hasher,
            new DummyTokenService(),
            new DummyAuditLogWriter(),
            new SystemClock(),
            NullLogger<AuthenticationService>.Instance);

        var result = await service.LoginAsync(new LoginCommand(email, password));

        Assert.False(result.IsSuccess);
        Assert.Null(result.AccessToken);
        Assert.Equal("Invalid email or password.", result.Error);
        Assert.Equal(0, hasher.CallCount); // Proves rejection occurred BEFORE hashing without dummy hash
    }

    [Fact]
    public async Task LoginAsync_EmailExceeding254Chars_RejectsBeforeHashing_WithGeneric401()
    {
        var hasher = new CountingPasswordHasher();
        var options = new DbContextOptionsBuilder<IdentityDbContext>().Options;
        var service = new AuthenticationService(
            new IdentityDbContext(options),
            new DummyUnitOfWork(),
            hasher,
            new DummyTokenService(),
            new DummyAuditLogWriter(),
            new SystemClock(),
            NullLogger<AuthenticationService>.Instance);

        var longEmail = new string('a', 247) + "@test.tn"; // 255 chars
        Assert.True(longEmail.Length > 254);

        var result = await service.LoginAsync(new LoginCommand(longEmail, "ValidPassword123!"));

        Assert.False(result.IsSuccess);
        Assert.Null(result.AccessToken);
        Assert.Equal("Invalid email or password.", result.Error);
        Assert.Equal(0, hasher.CallCount); // Proves rejection occurred BEFORE hashing
    }

    [Fact]
    public async Task LoginAsync_PasswordExceeding128Chars_RejectsBeforeHashing_WithGeneric401()
    {
        var hasher = new CountingPasswordHasher();
        var options = new DbContextOptionsBuilder<IdentityDbContext>().Options;
        var service = new AuthenticationService(
            new IdentityDbContext(options),
            new DummyUnitOfWork(),
            hasher,
            new DummyTokenService(),
            new DummyAuditLogWriter(),
            new SystemClock(),
            NullLogger<AuthenticationService>.Instance);

        var longPassword = new string('x', 129); // 129 chars
        Assert.True(longPassword.Length > 128);

        var result = await service.LoginAsync(new LoginCommand("user@test.tn", longPassword));

        Assert.False(result.IsSuccess);
        Assert.Null(result.AccessToken);
        Assert.Equal("Invalid email or password.", result.Error);
        Assert.Equal(0, hasher.CallCount); // Proves rejection occurred BEFORE hashing
    }
}
