namespace TunisiaEInvoicing.Api.Security;

using System;
using Microsoft.AspNetCore.Http;
using Microsoft.Net.Http.Headers;

public enum IfMatchStatus
{
    Missing,
    InvalidOrWeak,
    Valid
}

/// <summary>
/// Formats and parses opaque strong HTTP ETags derived from PostgreSQL's xmin concurrency token.
/// </summary>
public static class InvoiceEtag
{
    public static string Format(uint version)
    {
        Span<byte> bytes = stackalloc byte[4];
        BitConverter.TryWriteBytes(bytes, version);
        var encoded = Convert.ToBase64String(bytes).TrimEnd('=');
        return $"\"{encoded}\"";
    }

    public static IfMatchStatus TryParseIfMatch(HttpRequest request, out uint expectedVersion)
    {
        ArgumentNullException.ThrowIfNull(request);

        expectedVersion = 0;

        if (!request.Headers.TryGetValue(HeaderNames.IfMatch, out var rawValues) || rawValues.Count == 0)
        {
            return IfMatchStatus.Missing;
        }

        var combined = string.Join(",", rawValues.ToArray());
        if (string.IsNullOrWhiteSpace(combined))
        {
            return IfMatchStatus.Missing;
        }

        if (!EntityTagHeaderValue.TryParseList(rawValues, out var tags) || tags.Count != 1)
        {
            return IfMatchStatus.InvalidOrWeak;
        }

        var tag = tags[0];
        if (tag.IsWeak || string.Equals(tag.Tag.Value, "*", StringComparison.Ordinal))
        {
            return IfMatchStatus.InvalidOrWeak;
        }

        var unquoted = tag.Tag.Value?.Trim('"');
        if (string.IsNullOrWhiteSpace(unquoted) || unquoted.Length > 12)
        {
            return IfMatchStatus.InvalidOrWeak;
        }

        var padded = unquoted.Length % 4 == 0
            ? unquoted
            : unquoted + new string('=', 4 - (unquoted.Length % 4));

        try
        {
            var decoded = Convert.FromBase64String(padded);
            if (decoded.Length != 4)
            {
                return IfMatchStatus.InvalidOrWeak;
            }

            expectedVersion = BitConverter.ToUInt32(decoded, 0);
            return IfMatchStatus.Valid;
        }
        catch (FormatException)
        {
            return IfMatchStatus.InvalidOrWeak;
        }
    }
}
