namespace TunisiaEInvoicing.Api.Logging;

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using Serilog.Core;
using Serilog.Events;

/// <summary>
/// Serilog enricher that recursively sanitizes sensitive properties on structured log events.
/// <para>
/// <b>Honesty note:</b> This is best-effort redaction on structured log event properties.
/// It inspects property names and nested structural keys (StructureValue, DictionaryValue, SequenceValue).
/// It does NOT scan free-text log message templates, rendered message strings, or exception stack traces.
/// </para>
/// </summary>
public sealed class SensitiveDataEnricher : ILogEventEnricher
{
    private const string RedactedValue = "***REDACTED***";
    private static readonly char[] KeyDelimiters = ['.', '_', '-'];

    // Single source of truth for sensitive words (case-insensitive)
    private static readonly HashSet<string> SensitiveWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "Password",
        "PasswordHash",
        "Secret",
        "ClientSecret",
        "PrivateKey",
        "Token",
        "AuthToken",
        "AccessToken",
        "RefreshToken",
        "IdToken",
        "BearerToken",
        "Bearer",
        "Jwt",
        "ApiKey",
        "Authorization",
        "AuthorizationHeader",
        "CertPassword",
        "MatriculeFiscalSecret"
    };

    // Words that indicate non-sensitive usage when combined with "Token"
    private static readonly HashSet<string> TokenExclusionWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cancellation",
        "Count"
    };

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        var propertiesToUpdate = new List<KeyValuePair<string, LogEventPropertyValue>>();

        foreach (var property in logEvent.Properties)
        {
            if (IsSensitiveKey(property.Key))
            {
                propertiesToUpdate.Add(new KeyValuePair<string, LogEventPropertyValue>(
                    property.Key,
                    new ScalarValue(RedactedValue)));
            }
            else
            {
                var sanitizedValue = SanitizePropertyValue(property.Value);
                if (!ReferenceEquals(sanitizedValue, property.Value))
                {
                    propertiesToUpdate.Add(new KeyValuePair<string, LogEventPropertyValue>(
                        property.Key,
                        sanitizedValue));
                }
            }
        }

        foreach (var update in propertiesToUpdate)
        {
            logEvent.AddOrUpdateProperty(new LogEventProperty(update.Key, update.Value));
        }
    }

    private static LogEventPropertyValue SanitizePropertyValue(LogEventPropertyValue value)
    {
        return value switch
        {
            StructureValue structure => SanitizeStructure(structure),
            DictionaryValue dictionary => SanitizeDictionary(dictionary),
            SequenceValue sequence => SanitizeSequence(sequence),
            _ => value
        };
    }

    private static StructureValue SanitizeStructure(StructureValue structure)
    {
        var newProperties = new List<LogEventProperty>(structure.Properties.Count);
        var changed = false;

        foreach (var prop in structure.Properties)
        {
            if (IsSensitiveKey(prop.Name))
            {
                newProperties.Add(new LogEventProperty(prop.Name, new ScalarValue(RedactedValue)));
                changed = true;
            }
            else
            {
                var sanitized = SanitizePropertyValue(prop.Value);
                if (!ReferenceEquals(sanitized, prop.Value))
                {
                    changed = true;
                }
                newProperties.Add(new LogEventProperty(prop.Name, sanitized));
            }
        }

        return changed ? new StructureValue(newProperties, structure.TypeTag) : structure;
    }

    private static DictionaryValue SanitizeDictionary(DictionaryValue dictionary)
    {
        var newElements = new List<KeyValuePair<ScalarValue, LogEventPropertyValue>>(dictionary.Elements.Count);
        var changed = false;

        foreach (var kvp in dictionary.Elements)
        {
            var keyString = kvp.Key.Value?.ToString();
            if (!string.IsNullOrEmpty(keyString) && IsSensitiveKey(keyString))
            {
                newElements.Add(new KeyValuePair<ScalarValue, LogEventPropertyValue>(
                    kvp.Key,
                    new ScalarValue(RedactedValue)));
                changed = true;
            }
            else
            {
                var sanitized = SanitizePropertyValue(kvp.Value);
                if (!ReferenceEquals(sanitized, kvp.Value))
                {
                    changed = true;
                }
                newElements.Add(new KeyValuePair<ScalarValue, LogEventPropertyValue>(kvp.Key, sanitized));
            }
        }

        return changed ? new DictionaryValue(newElements) : dictionary;
    }

    private static SequenceValue SanitizeSequence(SequenceValue sequence)
    {
        var newElements = new List<LogEventPropertyValue>(sequence.Elements.Count);
        var changed = false;

        foreach (var item in sequence.Elements)
        {
            var sanitized = SanitizePropertyValue(item);
            if (!ReferenceEquals(sanitized, item))
            {
                changed = true;
            }
            newElements.Add(sanitized);
        }

        return changed ? new SequenceValue(newElements) : sequence;
    }

    /// <summary>
    /// Segment rule: splits the key on case transitions (PascalCase / camelCase),
    /// periods '.', underscores '_', and hyphens '-'.
    /// A key is sensitive if:
    /// 1. The key matches <see cref="SensitiveWords"/> directly (e.g. "ApiKey", "PrivateKey", "Password").
    /// 2. Any segment matches a sensitive word (e.g. "Secret" inside "ClientSecret" or "client_secret").
    /// 3. The key combines "Key" with "Api", "Private", or "Secret" (e.g. "api_key", "private-key").
    /// 4. The key contains "Token", UNLESS combined with an exclusion word like "Cancellation" or "Count"
    ///    (e.g. "CancellationToken" and "TokenCount" are safely preserved, while "Token" or "AuthToken" are redacted).
    /// </summary>
    public static bool IsSensitiveKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        // Direct full match (case-insensitive)
        if (SensitiveWords.Contains(key))
        {
            return true;
        }

        var segments = SplitKeyIntoSegments(key);

        var hasToken = false;
        var hasTokenExclusion = false;
        var hasSensitiveSegment = false;
        var hasKey = false;
        var hasKeyPrefix = false;

        foreach (var segment in segments)
        {
            if (string.Equals(segment, "Token", StringComparison.OrdinalIgnoreCase))
            {
                hasToken = true;
            }

            if (TokenExclusionWords.Contains(segment))
            {
                hasTokenExclusion = true;
            }

            if (string.Equals(segment, "Key", StringComparison.OrdinalIgnoreCase))
            {
                hasKey = true;
            }

            if (string.Equals(segment, "Api", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(segment, "Private", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(segment, "Secret", StringComparison.OrdinalIgnoreCase))
            {
                hasKeyPrefix = true;
            }

            if (SensitiveWords.Contains(segment))
            {
                if (!string.Equals(segment, "Token", StringComparison.OrdinalIgnoreCase))
                {
                    hasSensitiveSegment = true;
                }
            }
        }

        if (hasKey && hasKeyPrefix)
        {
            return true;
        }

        if (hasSensitiveSegment)
        {
            return true;
        }

        if (hasToken)
        {
            return !hasTokenExclusion;
        }

        return false;
    }

    private static List<string> SplitKeyIntoSegments(string key)
    {
        var parts = key.Split(KeyDelimiters, StringSplitOptions.RemoveEmptyEntries);
        var segments = new List<string>();

        foreach (var part in parts)
        {
            var matches = Regex.Matches(part, @"([A-Z]+(?![a-z])|[A-Z][a-z]+|[0-9]+|[a-z]+)");
            foreach (Match match in matches)
            {
                if (!string.IsNullOrEmpty(match.Value))
                {
                    segments.Add(match.Value);
                }
            }
        }

        return segments;
    }
}
