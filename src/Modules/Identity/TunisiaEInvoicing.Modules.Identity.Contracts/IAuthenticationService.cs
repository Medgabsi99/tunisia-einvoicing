namespace TunisiaEInvoicing.Modules.Identity.Contracts;

public interface IAuthenticationService
{
    Task<LoginResult> LoginAsync(LoginCommand command, CancellationToken cancellationToken = default);
}
