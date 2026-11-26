namespace TunisiaEInvoicing.Infrastructure.Shared;

public interface IDevDataSeeder
{
    Task SeedAsync(CancellationToken cancellationToken = default);
}
