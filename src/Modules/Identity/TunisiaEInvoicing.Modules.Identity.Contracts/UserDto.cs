namespace TunisiaEInvoicing.Modules.Identity.Contracts;

public sealed record UserDto(
    Guid Id,
    Guid TenantId,
    string Email,
    UserRole Role,
    bool IsActive,
    DateTimeOffset CreatedAt);
