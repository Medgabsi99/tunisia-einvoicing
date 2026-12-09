namespace TunisiaEInvoicing.Modules.Identity.Services;

using System;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Audit.Contracts;
using TunisiaEInvoicing.Modules.Identity.Contracts;
using TunisiaEInvoicing.Modules.Identity.Domain;
using TunisiaEInvoicing.Modules.Identity.Persistence;

internal sealed class AuthenticationService : IAuthenticationService
{
    private const string GenericErrorMessage = "Invalid email or password.";
    private const int MaxEmailLength = 254;
    private const int MaxPasswordLength = 128;

    private static readonly User DummyUser = new(Guid.NewGuid(), TenantId.New(), "dummy@domain.local", "dummy", UserRole.Auditor, DateTimeOffset.UtcNow);
    private static readonly string DummyPasswordHash = new PasswordHasher<User>().HashPassword(DummyUser, "Dummy_Password_123!");

    private static readonly Action<ILogger, Exception?> LogUnknownUserFailed =
        LoggerMessage.Define(LogLevel.Warning, new EventId(101, "UnknownUserFailed"), "Failed login attempt for non-existent user email.");

    private static readonly Action<ILogger, Guid, Exception?> LogInactiveUserFailed =
        LoggerMessage.Define<Guid>(LogLevel.Warning, new EventId(102, "InactiveUserFailed"), "Failed login attempt for inactive user '{UserId}'.");

    private static readonly Action<ILogger, Guid, DateTimeOffset?, Exception?> LogLockedOutUser =
        LoggerMessage.Define<Guid, DateTimeOffset?>(LogLevel.Warning, new EventId(103, "LockedOutUser"), "Login attempt for locked out user '{UserId}'. Lockout end: {LockoutEnd}.");

    private readonly IdentityDbContext _dbContext;
    private readonly IUnitOfWork _unitOfWork;
    private readonly IPasswordHasher<User> _passwordHasher;
    private readonly ITokenService _tokenService;
    private readonly IAuditLogWriter _auditLogWriter;
    private readonly ISystemClock _clock;
    private readonly ILogger<AuthenticationService> _logger;

    public AuthenticationService(
        IdentityDbContext dbContext,
        IUnitOfWork unitOfWork,
        IPasswordHasher<User> passwordHasher,
        ITokenService tokenService,
        IAuditLogWriter auditLogWriter,
        ISystemClock clock,
        ILogger<AuthenticationService> logger)
    {
        _dbContext = dbContext ?? throw new ArgumentNullException(nameof(dbContext));
        _unitOfWork = unitOfWork ?? throw new ArgumentNullException(nameof(unitOfWork));
        _passwordHasher = passwordHasher ?? throw new ArgumentNullException(nameof(passwordHasher));
        _tokenService = tokenService ?? throw new ArgumentNullException(nameof(tokenService));
        _auditLogWriter = auditLogWriter ?? throw new ArgumentNullException(nameof(auditLogWriter));
        _clock = clock ?? throw new ArgumentNullException(nameof(clock));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<LoginResult> LoginAsync(LoginCommand command, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(command);

        var now = _clock.UtcNow;

        // Input limits (Requirement 4): reject email > 254, password > 128, or empty BEFORE hashing
        if (string.IsNullOrWhiteSpace(command.Email) ||
            string.IsNullOrWhiteSpace(command.Password) ||
            command.Email.Length > MaxEmailLength ||
            command.Password.Length > MaxPasswordLength)
        {
            return new LoginResult(false, null, null, null, GenericErrorMessage);
        }

        var normalizedEmail = User.NormalizeEmail(command.Email);

        // Bypassing global tenant filter because login occurs before a tenant is authenticated (ADR 0005)
        // Confined to this method and allow-listed in Architecture Rule 5 IL scan
        var user = await _dbContext.Users.IgnoreQueryFilters()
            .AsNoTracking()
            .FirstOrDefaultAsync(u => u.Email == normalizedEmail, cancellationToken);

        // 1. Unknown user path (Requirement 3: exactly one dummy hash verification)
        if (user is null)
        {
            _passwordHasher.VerifyHashedPassword(DummyUser, DummyPasswordHash, command.Password);
            LogUnknownUserFailed(_logger, null);
            return new LoginResult(false, null, null, null, GenericErrorMessage);
        }

        // 2. Inactive account path (Requirement 3: exactly one dummy hash verification)
        if (!user.IsActive)
        {
            _passwordHasher.VerifyHashedPassword(DummyUser, DummyPasswordHash, command.Password);
            LogInactiveUserFailed(_logger, user.Id, null);
            return new LoginResult(false, null, null, null, GenericErrorMessage);
        }

        // 3. Account locked out path (Requirement 3: exactly one dummy hash verification)
        if (user.IsLockedOut(now))
        {
            _passwordHasher.VerifyHashedPassword(DummyUser, DummyPasswordHash, command.Password);
            LogLockedOutUser(_logger, user.Id, user.LockoutEnd, null);
            return new LoginResult(false, null, null, null, GenericErrorMessage);
        }

        // 4. Verify password (Requirement 3: exactly one real hash verification)
        var verificationResult = _passwordHasher.VerifyHashedPassword(user, user.PasswordHash, command.Password);

        if (verificationResult == PasswordVerificationResult.Failed)
        {
            // Persist failed-attempt increment + audit records atomically in one UnitOfWork transaction.
            await _unitOfWork.BeginTransactionAsync(cancellationToken);
            try
            {
                var (failedCount, lockoutEnd) = await RecordFailedLoginAtomicAsync(user.Id, now, cancellationToken);

                await _auditLogWriter.WriteAsync(new AuditEntry(
                    Guid.NewGuid(),
                    user.TenantId.Value,
                    "User",
                    user.Id.ToString(),
                    "UserLoginFailed",
                    $"Failed password attempt for user '{user.Id}'. Failed count: {failedCount}.",
                    now), cancellationToken);

                if (lockoutEnd.HasValue && lockoutEnd.Value > now)
                {
                    await _auditLogWriter.WriteAsync(new AuditEntry(
                        Guid.NewGuid(),
                        user.TenantId.Value,
                        "User",
                        user.Id.ToString(),
                        "UserAccountLocked",
                        $"User account locked out until {lockoutEnd.Value} after repeated failed attempts.",
                        now), cancellationToken);
                }

                await _unitOfWork.CommitAsync(cancellationToken);
            }
            catch
            {
                await _unitOfWork.RollbackAsync(CancellationToken.None);
                throw;
            }

            return new LoginResult(false, null, null, null, GenericErrorMessage);
        }

        // 5. Successful login (atomic lockout reset + audit entry in one UnitOfWork transaction)
        var jti = Guid.NewGuid();
        var userDto = user.ToDto();
        var token = _tokenService.GenerateAccessToken(userDto, jti, now);

        await _unitOfWork.BeginTransactionAsync(cancellationToken);
        try
        {
            await RecordSuccessfulLoginAtomicAsync(user.Id, cancellationToken);

            await _auditLogWriter.WriteAsync(new AuditEntry(
                Guid.NewGuid(),
                user.TenantId.Value,
                "User",
                user.Id.ToString(),
                "UserLoginSuccess",
                $"User '{user.Id}' logged in successfully.",
                now), cancellationToken);

            await _unitOfWork.CommitAsync(cancellationToken);
        }
        catch
        {
            await _unitOfWork.RollbackAsync(CancellationToken.None);
            throw;
        }

        return new LoginResult(true, token, _tokenService.ExpirationSeconds, userDto, null);
    }

    private async Task<(int FailedCount, DateTimeOffset? LockoutEnd)> RecordFailedLoginAtomicAsync(
        Guid userId,
        DateTimeOffset now,
        CancellationToken cancellationToken)
    {
        var lockoutEndTarget = now.AddMinutes(15);
        var connection = _dbContext.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = _dbContext.Database.CurrentTransaction?.GetDbTransaction();
        cmd.CommandText = @"
            UPDATE identity.users
            SET failed_attempt_count = failed_attempt_count + 1,
                lockout_end = CASE WHEN failed_attempt_count + 1 >= 5 THEN @lockoutEnd ELSE lockout_end END
            WHERE id = @id
            RETURNING failed_attempt_count, lockout_end;";

        var pLockout = cmd.CreateParameter();
        pLockout.ParameterName = "lockoutEnd";
        pLockout.Value = lockoutEndTarget;
        cmd.Parameters.Add(pLockout);

        var pId = cmd.CreateParameter();
        pId.ParameterName = "id";
        pId.Value = userId;
        cmd.Parameters.Add(pId);

        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            var count = reader.GetInt32(0);
            DateTimeOffset? lockout = reader.IsDBNull(1) ? null : reader.GetDateTime(1);
            return (count, lockout);
        }

        return (0, null);
    }

    private async Task RecordSuccessfulLoginAtomicAsync(
        Guid userId,
        CancellationToken cancellationToken)
    {
        var connection = _dbContext.Database.GetDbConnection();
        if (connection.State != ConnectionState.Open)
        {
            await connection.OpenAsync(cancellationToken);
        }

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = _dbContext.Database.CurrentTransaction?.GetDbTransaction();
        cmd.CommandText = "UPDATE identity.users SET failed_attempt_count = 0, lockout_end = NULL WHERE id = @id;";

        var pId = cmd.CreateParameter();
        pId.ParameterName = "id";
        pId.Value = userId;
        cmd.Parameters.Add(pId);

        await cmd.ExecuteNonQueryAsync(cancellationToken);
    }
}
