namespace TunisiaEInvoicing.Modules.Identity.Contracts;

public sealed record LoginCommand(
    string Email,
    string Password);
