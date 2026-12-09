namespace TunisiaEInvoicing.Modules.Audit.Persistence;

using System;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

internal static class AuditHashCalculator
{
    public static readonly string GenesisHash = new('0', 64);

    public static DateTimeOffset TruncateToMicroseconds(DateTimeOffset timestamp)
    {
        var utc = timestamp.ToUniversalTime();
        var truncatedTicks = utc.UtcTicks - (utc.UtcTicks % 10L);
        return new DateTimeOffset(truncatedTicks, TimeSpan.Zero);
    }

    public static string ComputeEntryHash(
        Guid tenantId,
        long sequenceNumber,
        Guid id,
        DateTimeOffset createdAt,
        string entityType,
        string entityId,
        string action,
        string? details,
        string previousHash)
    {
        var normalizedCreatedAt = TruncateToMicroseconds(createdAt)
            .UtcDateTime
            .ToString("yyyy-MM-dd'T'HH:mm:ss.ffffff'Z'", CultureInfo.InvariantCulture);

        var detailsPart = details is null
            ? "NULL"
            : $"{Encoding.UTF8.GetByteCount(details).ToString(CultureInfo.InvariantCulture)}:{details}";

        var canonical = string.Concat(
            "audit-v1\n",
            tenantId.ToString("D"), "\n",
            sequenceNumber.ToString(CultureInfo.InvariantCulture), "\n",
            id.ToString("D"), "\n",
            normalizedCreatedAt, "\n",
            Encoding.UTF8.GetByteCount(entityType).ToString(CultureInfo.InvariantCulture), ":", entityType, "\n",
            Encoding.UTF8.GetByteCount(entityId).ToString(CultureInfo.InvariantCulture), ":", entityId, "\n",
            Encoding.UTF8.GetByteCount(action).ToString(CultureInfo.InvariantCulture), ":", action, "\n",
            detailsPart, "\n",
            previousHash);

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }
}
