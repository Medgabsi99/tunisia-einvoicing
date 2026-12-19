namespace TunisiaEInvoicing.Api.Security;

using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using TunisiaEInvoicing.Api.Contracts.Invoices;

public sealed record StrictJsonParseResult<T>(
    bool IsSuccess,
    T? Value,
    int StatusCode,
    string? ErrorCode,
    string? Detail,
    Dictionary<string, string[]>? Errors);

/// <summary>
/// Parses JSON request bodies strictly with size enforcement, malformed JSON reporting,
/// and mass-assignment rejection of any unknown/forbidden properties.
/// </summary>
public static partial class StrictJsonBodyParser
{
    public const int MaxInvoiceRequestBodyBytes = 65_536; // 64 KiB [ADR 0006]

    private static readonly JsonSerializerOptions StrictOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowTrailingCommas = false,
        ReadCommentHandling = JsonCommentHandling.Disallow
    };

    public static async Task<StrictJsonParseResult<T>> ParseRequiredAsync<T>(
        HttpRequest request,
        CancellationToken cancellationToken) where T : class
    {
        ArgumentNullException.ThrowIfNull(request);

        var (bytes, tooLarge) = await ReadBoundedBodyAsync(request, MaxInvoiceRequestBodyBytes, cancellationToken);
        if (tooLarge)
        {
            return new StrictJsonParseResult<T>(
                false,
                null,
                StatusCodes.Status413PayloadTooLarge,
                "request.payload_too_large",
                $"Request body exceeds the maximum allowed size of {MaxInvoiceRequestBodyBytes} bytes.",
                null);
        }

        if (bytes.Length == 0 || IsWhitespaceOnly(bytes))
        {
            return new StrictJsonParseResult<T>(
                false,
                null,
                StatusCodes.Status400BadRequest,
                "request.malformed_json",
                "Request body must be a valid non-empty JSON object.",
                new Dictionary<string, string[]> { ["$"] = ["Request body must not be empty."] });
        }

        try
        {
            var value = JsonSerializer.Deserialize<T>(bytes, StrictOptions);
            if (value is null)
            {
                return new StrictJsonParseResult<T>(
                    false,
                    null,
                    StatusCodes.Status400BadRequest,
                    "request.malformed_json",
                    "Request body must be a non-null JSON object.",
                    new Dictionary<string, string[]> { ["$"] = ["Request body must not be null."] });
            }

            return new StrictJsonParseResult<T>(true, value, StatusCodes.Status200OK, null, null, null);
        }
        catch (JsonException ex)
        {
            return BuildJsonErrorResult<T>(ex);
        }
    }

    public static async Task<StrictJsonParseResult<EmptyIssueHttpRequest>> ParseOptionalEmptyObjectAsync(
        HttpRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        var (bytes, tooLarge) = await ReadBoundedBodyAsync(request, MaxInvoiceRequestBodyBytes, cancellationToken);
        if (tooLarge)
        {
            return new StrictJsonParseResult<EmptyIssueHttpRequest>(
                false,
                null,
                StatusCodes.Status413PayloadTooLarge,
                "request.payload_too_large",
                $"Request body exceeds the maximum allowed size of {MaxInvoiceRequestBodyBytes} bytes.",
                null);
        }

        if (bytes.Length == 0 || IsWhitespaceOnly(bytes))
        {
            return new StrictJsonParseResult<EmptyIssueHttpRequest>(
                true,
                new EmptyIssueHttpRequest(),
                StatusCodes.Status200OK,
                null,
                null,
                null);
        }

        try
        {
            var value = JsonSerializer.Deserialize<EmptyIssueHttpRequest>(bytes, StrictOptions);
            if (value is null)
            {
                return new StrictJsonParseResult<EmptyIssueHttpRequest>(
                    false,
                    null,
                    StatusCodes.Status400BadRequest,
                    "request.malformed_json",
                    "Endpoint accepts either an empty body or '{}'.",
                    new Dictionary<string, string[]> { ["$"] = ["Request body must not be null."] });
            }

            return new StrictJsonParseResult<EmptyIssueHttpRequest>(
                true,
                value,
                StatusCodes.Status200OK,
                null,
                null,
                null);
        }
        catch (JsonException ex)
        {
            return BuildJsonErrorResult<EmptyIssueHttpRequest>(ex);
        }
    }

    private static StrictJsonParseResult<T> BuildJsonErrorResult<T>(JsonException ex) where T : class
    {
        var unmappedMatch = UnmappedPropertyRegex().Match(ex.Message);
        if (unmappedMatch.Success)
        {
            var propName = unmappedMatch.Groups[1].Value;
            var fieldKey = string.IsNullOrWhiteSpace(ex.Path) || ex.Path == "$"
                ? propName
                : $"{ex.Path.TrimStart('$', '.')}.{propName}";

            return new StrictJsonParseResult<T>(
                false,
                null,
                StatusCodes.Status400BadRequest,
                "request.unknown_property",
                $"Unknown or forbidden property '{propName}' is not allowed.",
                new Dictionary<string, string[]>
                {
                    [fieldKey] = [$"Property '{propName}' is unknown or forbidden."]
                });
        }

        var pathKey = string.IsNullOrWhiteSpace(ex.Path) || ex.Path == "$"
            ? "$"
            : ex.Path.TrimStart('$', '.');

        return new StrictJsonParseResult<T>(
            false,
            null,
            StatusCodes.Status400BadRequest,
            "request.malformed_json",
            "The JSON payload is malformed or contains invalid field types.",
            new Dictionary<string, string[]>
            {
                [pathKey] = ["Invalid JSON syntax or field value type."]
            });
    }

    public static async Task<(byte[] Bytes, bool TooLarge)> ReadBoundedBodyAsync(
        HttpRequest request,
        int maxBytes,
        CancellationToken cancellationToken)
    {
        if (request.ContentLength.HasValue && request.ContentLength.Value > maxBytes)
        {
            return ([], true);
        }

        using var ms = new MemoryStream();
        var buffer = new byte[Math.Min(4096, maxBytes + 1)];
        var totalRead = 0;

        while (true)
        {
            var maxToRead = Math.Min(buffer.Length, (maxBytes - totalRead) + 1);
            var read = await request.Body.ReadAsync(buffer.AsMemory(0, maxToRead), cancellationToken);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
            if (totalRead > maxBytes)
            {
                return ([], true);
            }

            ms.Write(buffer, 0, read);
        }

        return (ms.ToArray(), false);
    }

    private static bool IsWhitespaceOnly(byte[] bytes)
    {
        foreach (var b in bytes)
        {
            if (b is not ((byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n'))
            {
                return false;
            }
        }

        return true;
    }

    [GeneratedRegex(@"The JSON property '([^']+)' could not be mapped", RegexOptions.CultureInvariant)]
    private static partial Regex UnmappedPropertyRegex();
}
