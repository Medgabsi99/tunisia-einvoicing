namespace TunisiaEInvoicing.MockTtnGateway;

using System;
using System.Collections.Generic;
using Serilog.Core;
using Serilog.Events;

/// <summary>
/// Best-effort Serilog enricher for the Mock TTN gateway that redacts API keys, XML bodies,
/// receipts, tokens, passwords, and query strings from structured log properties.
/// </summary>
internal sealed class MockTtnSensitiveDataEnricher : ILogEventEnricher
{
    private const string RedactedValue = "***REDACTED***";
    private static readonly char[] KeyDelimiters = ['.', '_', '-'];

    private static readonly HashSet<string> SensitiveWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "Password",
        "Secret",
        "PrivateKey",
        "Token",
        "Bearer",
        "ApiKey",
        "Authorization",
        "PfxPassword",
        "PfxPath",
        "Certificate",
        "Receipt",
        "Xml",
        "Body",
        "Payload",
        "RawData"
    };

    private static readonly HashSet<string> ExclusionWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "Cancellation",
        "Count",
        "ContentType",
        "ContentLength"
    };

    private static readonly HashSet<string> QueryPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "QueryString",
        "Query",
        "RawTarget",
        "RequestQuery"
    };

    private static readonly HashSet<string> UrlPathPropertyNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Url",
        "Uri",
        "Path",
        "RequestPath",
        "PathAndQuery",
        "OriginalPath"
    };

    public void Enrich(LogEvent logEvent, ILogEventPropertyFactory propertyFactory)
    {
        var updates = new List<KeyValuePair<string, LogEventPropertyValue>>();

        foreach (var property in logEvent.Properties)
        {
            if (TrySanitizeByKey(property.Key, property.Value, out var redacted))
            {
                if (!ReferenceEquals(redacted, property.Value))
                {
                    updates.Add(new KeyValuePair<string, LogEventPropertyValue>(property.Key, redacted));
                }
            }
            else
            {
                var sanitized = SanitizePropertyValue(property.Value);
                if (!ReferenceEquals(sanitized, property.Value))
                {
                    updates.Add(new KeyValuePair<string, LogEventPropertyValue>(property.Key, sanitized));
                }
            }
        }

        foreach (var update in updates)
        {
            logEvent.AddOrUpdateProperty(new LogEventProperty(update.Key, update.Value));
        }
    }

    private static bool TrySanitizeByKey(
        string key,
        LogEventPropertyValue currentValue,
        out LogEventPropertyValue sanitizedValue)
    {
        if (IsSensitivePropertyName(key))
        {
            sanitizedValue = new ScalarValue(RedactedValue);
            return true;
        }

        if (QueryPropertyNames.Contains(key))
        {
            if (currentValue is ScalarValue { Value: string queryStr } && !string.IsNullOrEmpty(queryStr))
            {
                sanitizedValue = new ScalarValue(string.Empty);
                return true;
            }

            sanitizedValue = currentValue;
            return true;
        }

        if (UrlPathPropertyNames.Contains(key) &&
            currentValue is ScalarValue { Value: string urlStr } &&
            urlStr.IndexOf('?', StringComparison.Ordinal) is int qIdx and >= 0)
        {
            sanitizedValue = new ScalarValue(urlStr[..qIdx]);
            return true;
        }

        sanitizedValue = currentValue;
        return false;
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
        var changed = false;
        var props = new List<LogEventProperty>(structure.Properties.Count);
        foreach (var prop in structure.Properties)
        {
            if (TrySanitizeByKey(prop.Name, prop.Value, out var sanitized))
            {
                if (!ReferenceEquals(sanitized, prop.Value))
                {
                    changed = true;
                }

                props.Add(new LogEventProperty(prop.Name, sanitized));
            }
            else
            {
                var nested = SanitizePropertyValue(prop.Value);
                if (!ReferenceEquals(nested, prop.Value))
                {
                    changed = true;
                }

                props.Add(new LogEventProperty(prop.Name, nested));
            }
        }

        return changed ? new StructureValue(props, structure.TypeTag) : structure;
    }

    private static DictionaryValue SanitizeDictionary(DictionaryValue dictionary)
    {
        var changed = false;
        var elements = new List<KeyValuePair<ScalarValue, LogEventPropertyValue>>(dictionary.Elements.Count);
        foreach (var entry in dictionary.Elements)
        {
            var keyName = entry.Key.Value?.ToString() ?? string.Empty;
            if (TrySanitizeByKey(keyName, entry.Value, out var sanitized))
            {
                if (!ReferenceEquals(sanitized, entry.Value))
                {
                    changed = true;
                }

                elements.Add(new KeyValuePair<ScalarValue, LogEventPropertyValue>(entry.Key, sanitized));
            }
            else
            {
                var nested = SanitizePropertyValue(entry.Value);
                if (!ReferenceEquals(nested, entry.Value))
                {
                    changed = true;
                }

                elements.Add(new KeyValuePair<ScalarValue, LogEventPropertyValue>(entry.Key, nested));
            }
        }

        return changed ? new DictionaryValue(elements) : dictionary;
    }

    private static SequenceValue SanitizeSequence(SequenceValue sequence)
    {
        var changed = false;
        var elements = new List<LogEventPropertyValue>(sequence.Elements.Count);
        foreach (var item in sequence.Elements)
        {
            var nested = SanitizePropertyValue(item);
            if (!ReferenceEquals(nested, item))
            {
                changed = true;
            }

            elements.Add(nested);
        }

        return changed ? new SequenceValue(elements) : sequence;
    }

    private static bool IsSensitivePropertyName(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
        {
            return false;
        }

        var tokens = Tokenize(key);
        foreach (var exclusion in ExclusionWords)
        {
            if (tokens.Contains(exclusion))
            {
                return false;
            }
        }

        foreach (var token in tokens)
        {
            if (SensitiveWords.Contains(token))
            {
                return true;
            }
        }

        return false;
    }

    private static HashSet<string> Tokenize(string key)
    {
        var result = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in key.Split(KeyDelimiters, StringSplitOptions.RemoveEmptyEntries))
        {
            var start = 0;
            for (var i = 1; i < part.Length; i++)
            {
                var isBoundary = char.IsUpper(part[i]) && char.IsLower(part[i - 1]);
                if (isBoundary)
                {
                    result.Add(part[start..i]);
                    start = i;
                }
            }

            result.Add(part[start..]);
        }

        return result;
    }
}
