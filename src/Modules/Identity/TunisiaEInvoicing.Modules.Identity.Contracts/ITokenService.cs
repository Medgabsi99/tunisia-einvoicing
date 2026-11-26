namespace TunisiaEInvoicing.Modules.Identity.Contracts;

using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;

public interface ITokenService
{
    int ExpirationSeconds { get; }
    string GenerateAccessToken(UserDto user, Guid jti, DateTimeOffset now);
    Task<TokenValidationResult> ValidateTokenAsync(string token, CancellationToken cancellationToken = default);
    Task<ClaimsPrincipal> ValidateTokenToPrincipalAsync(string token, CancellationToken cancellationToken = default);
}
