namespace TunisiaEInvoicing.Modules.Invoicing.Persistence;

using System.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using TunisiaEInvoicing.Infrastructure.Shared;
using TunisiaEInvoicing.Modules.Invoicing.Contracts;

internal sealed class PostgresNumberSequenceAllocator : INumberSequenceAllocator
{
    private readonly InvoicingDbContext _dbContext;

    public PostgresNumberSequenceAllocator(InvoicingDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public async Task<int> AllocateNextAsync(
        TenantId tenantId,
        string series,
        int fiscalYear,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(series);

        var conn = _dbContext.Database.GetDbConnection();
        if (conn.State != ConnectionState.Open)
        {
            await conn.OpenAsync(cancellationToken);
        }

        await using var cmd = conn.CreateCommand();
        var currentTx = _dbContext.Database.CurrentTransaction;
        if (currentTx is not null)
        {
            cmd.Transaction = currentTx.GetDbTransaction();
        }

        cmd.CommandText = @"
INSERT INTO invoicing.number_sequences (tenant_id, series, fiscal_year, last_value)
VALUES (@tenantId, @series, @fiscalYear, 1)
ON CONFLICT (tenant_id, series, fiscal_year)
DO UPDATE SET last_value = invoicing.number_sequences.last_value + 1
RETURNING last_value;";

        var pTenant = cmd.CreateParameter();
        pTenant.ParameterName = "@tenantId";
        pTenant.Value = tenantId.Value;
        cmd.Parameters.Add(pTenant);

        var pSeries = cmd.CreateParameter();
        pSeries.ParameterName = "@series";
        pSeries.Value = series;
        cmd.Parameters.Add(pSeries);

        var pYear = cmd.CreateParameter();
        pYear.ParameterName = "@fiscalYear";
        pYear.Value = fiscalYear;
        cmd.Parameters.Add(pYear);

        var result = await cmd.ExecuteScalarAsync(cancellationToken);
        if (result is null or DBNull)
        {
            throw new InvalidOperationException("Failed to allocate next sequence number.");
        }

        var nextVal = Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture);
        if (nextVal > 999_999)
        {
            throw new NumberSequenceOverflowException(
                series,
                fiscalYear,
                nextVal,
                $"Sequence number {nextVal} exceeds maximum allowed 999,999 for series '{series}' in fiscal year {fiscalYear} [ASSUMPTION A14].");
        }

        return nextVal;
    }
}
