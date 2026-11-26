namespace TunisiaEInvoicing.Modules.Identity.Contracts;

public sealed record LoginResult(
    bool IsSuccess,
    string? AccessToken,
    int? ExpiresIn,
    UserDto? User,
    string? Error);
