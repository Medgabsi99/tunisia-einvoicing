namespace TunisiaEInvoicing.Identity.UnitTests;

using System;
using System.Buffers.Binary;
using Microsoft.AspNetCore.Identity;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Domain;
using Xunit;

public sealed class PasswordHasherTests
{
    private readonly PasswordHasher<User> _hasher = new();
    private readonly User _testUser = new(
        Guid.NewGuid(),
        TenantId.New(),
        "admin@enterprise.tn",
        "dummy-hash",
        UserRole.Admin,
        DateTimeOffset.UtcNow);

    [Fact]
    public void HashPassword_ProducesDocumentedV3Pbkdf2Format()
    {
        const string password = "ComplexP@ssw0rd!2026";

        var hash = _hasher.HashPassword(_testUser, password);

        Assert.NotNull(hash);
        Assert.NotEmpty(hash);

        // Verify ASP.NET Core Identity V3 documented format:
        // Byte 0: 0x01 (Format marker for V3: PBKDF2 with HMAC-SHA256, 128-bit salt, 256-bit subkey)
        // Bytes 1-4: KeyDerivationPrf (0x00000001 = HMACSHA256)
        // Bytes 5-8: Iteration count (big-endian integer)
        // Bytes 9-12: Salt length (big-endian integer = 16)
        // Bytes 13-28: Salt (16 bytes)
        // Bytes 29-60: Subkey (32 bytes)
        // Total length = 61 bytes
        var bytes = Convert.FromBase64String(hash);
        Assert.Equal(61, bytes.Length);
        Assert.Equal(0x01, bytes[0]);

        var prf = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(1, 4));
        Assert.Equal(2, prf); // KeyDerivationPrf.HMACSHA512 = 2 (ASP.NET Core Identity .NET 10 V3 default)

        var iterCount = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(5, 4));
        Assert.True(iterCount >= 10000, $"Iteration count should be >= 10000, but was {iterCount}");

        var saltLength = BinaryPrimitives.ReadInt32BigEndian(bytes.AsSpan(9, 4));
        Assert.Equal(16, saltLength); // 128-bit salt
    }

    [Fact]
    public void VerifyHashedPassword_WithCorrectPassword_ReturnsSuccess()
    {
        const string password = "SecurePassword#987";
        var hash = _hasher.HashPassword(_testUser, password);

        var result = _hasher.VerifyHashedPassword(_testUser, hash, password);

        Assert.True(result == PasswordVerificationResult.Success || result == PasswordVerificationResult.SuccessRehashNeeded);
    }

    [Fact]
    public void VerifyHashedPassword_WithWrongPassword_ReturnsFailed()
    {
        const string password = "SecurePassword#987";
        var hash = _hasher.HashPassword(_testUser, password);

        var result = _hasher.VerifyHashedPassword(_testUser, hash, "WrongPassword#123");

        Assert.Equal(PasswordVerificationResult.Failed, result);
    }

    [Fact]
    public void PasswordPolicy_ValidPassword_ReturnsTrue()
    {
        Assert.True(PasswordPolicy.IsValid("ValidP@ssw0rd1", out var error));
        Assert.Null(error);
        PasswordPolicy.Validate("ValidP@ssw0rd1"); // Should not throw
    }

    [Theory]
    [InlineData("Short1!")]               // < 8 chars
    [InlineData("nouppercase123!")]       // missing uppercase
    [InlineData("NOLOWERCASE123!")]       // missing lowercase
    [InlineData("NoDigitsHere!@#")]       // missing digit
    [InlineData("NoSpecialChars123")]     // missing special char
    [InlineData("")]                      // empty
    [InlineData(null)]                    // null
    public void PasswordPolicy_InvalidPassword_ReturnsFalse(string? password)
    {
        Assert.False(PasswordPolicy.IsValid(password, out var error));
        Assert.NotNull(error);
        Assert.ThrowsAny<ArgumentException>(() => PasswordPolicy.Validate(password));
    }

    [Fact]
    public void PasswordPolicy_TooLongPassword_ReturnsFalse()
    {
        var longPassword = new string('A', 126) + "a1!"; // 129 chars
        Assert.False(PasswordPolicy.IsValid(longPassword, out var error));
        Assert.Contains("cannot exceed", error);
    }

    [Theory]
    [InlineData("Admin@Enterprise.TN ", "admin@enterprise.tn")]
    [InlineData("  user.name+tag@DOMAIN.COM  ", "user.name+tag@domain.com")]
    [InlineData("test@TEST.tn", "test@test.tn")]
    public void NormalizeEmail_TrimsAndLowercases(string input, string expected)
    {
        var normalized = User.NormalizeEmail(input);
        Assert.Equal(expected, normalized);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void NormalizeEmail_NullOrWhitespace_ThrowsArgumentException(string? input)
    {
        Assert.ThrowsAny<ArgumentException>(() => User.NormalizeEmail(input!));
    }

    [Fact]
    public void User_LockoutLifecycle_WorksCorrectly()
    {
        var now = DateTimeOffset.UtcNow;
        var user = new User(
            Guid.NewGuid(),
            TenantId.New(),
            "locked@test.tn",
            "dummy-hash",
            UserRole.Accountant,
            now);

        Assert.False(user.IsLockedOut(now));
        Assert.Equal(0, user.FailedAttemptCount);

        for (var i = 1; i <= 4; i++)
        {
            user.RecordFailedLogin(now, maxAttempts: 5, lockoutDuration: TimeSpan.FromMinutes(15));
            Assert.False(user.IsLockedOut(now));
            Assert.Equal(i, user.FailedAttemptCount);
        }

        user.RecordFailedLogin(now, maxAttempts: 5, lockoutDuration: TimeSpan.FromMinutes(15));
        Assert.True(user.IsLockedOut(now));
        Assert.Equal(5, user.FailedAttemptCount);
        Assert.NotNull(user.LockoutEnd);
        Assert.Equal(now.AddMinutes(15), user.LockoutEnd.Value);

        Assert.False(user.IsLockedOut(now.AddMinutes(16)));

        user.RecordSuccessfulLogin();
        Assert.False(user.IsLockedOut(now));
        Assert.Equal(0, user.FailedAttemptCount);
        Assert.Null(user.LockoutEnd);
    }
}
