namespace TunisiaEInvoicing.Modules.Identity.Contracts;

public sealed record TokenValidationResult(
    bool IsValid,
    Guid? UserId,
    Guid? TenantId,
    string? Email,
    string? Role,
    string? Error);
