namespace TunisiaEInvoicing.Modules.Identity.Domain;

using System;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Identity.Contracts;

internal sealed class User
{
    public Guid Id { get; private set; }
    public TenantId TenantId { get; private set; }
    public string Email { get; private set; } = string.Empty;
    public string PasswordHash { get; private set; } = string.Empty;
    public UserRole Role { get; private set; }
    public int FailedAttemptCount { get; private set; }
    public DateTimeOffset? LockoutEnd { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public bool IsActive { get; private set; }

    private User() { } // EF Core constructor

    public User(
        Guid id,
        TenantId tenantId,
        string email,
        string passwordHash,
        UserRole role,
        DateTimeOffset createdAt,
        bool isActive = true)
    {
        Id = id == Guid.Empty ? Guid.NewGuid() : id;
        TenantId = tenantId;
        Email = NormalizeEmail(email);
        ArgumentException.ThrowIfNullOrWhiteSpace(passwordHash);
        PasswordHash = passwordHash;
        Role = role;
        CreatedAt = createdAt;
        IsActive = isActive;
        FailedAttemptCount = 0;
        LockoutEnd = null;
    }

    public static string NormalizeEmail(string email)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(email);
        return email.Trim().ToLowerInvariant();
    }

    public bool IsLockedOut(DateTimeOffset now)
    {
        return LockoutEnd.HasValue && LockoutEnd.Value > now;
    }

    public void RecordFailedLogin(DateTimeOffset now, int maxAttempts = 5, TimeSpan? lockoutDuration = null)
    {
        FailedAttemptCount++;
        if (FailedAttemptCount >= maxAttempts)
        {
            LockoutEnd = now.Add(lockoutDuration ?? TimeSpan.FromMinutes(15));
        }
    }

    public void RecordSuccessfulLogin()
    {
        FailedAttemptCount = 0;
        LockoutEnd = null;
    }

    public void SetPassword(string newPasswordHash)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(newPasswordHash);
        PasswordHash = newPasswordHash;
    }

    public void Deactivate()
    {
        IsActive = false;
    }

    public UserDto ToDto() => new(Id, TenantId.Value, Email, Role, IsActive, CreatedAt);
}
