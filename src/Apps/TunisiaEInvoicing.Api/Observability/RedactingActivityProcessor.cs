namespace TunisiaEInvoicing.Api.Observability;

using System;
using System.Diagnostics;
using System.Linq;
using OpenTelemetry;
using TunisiaEInvoicing.Infrastructure.Shared;

/// <summary>
/// Scrubs sensitive request/response metadata, query strings, headers, bodies, and raw exception messages
/// from OpenTelemetry spans before export.
/// </summary>
internal sealed class RedactingActivityProcessor : BaseProcessor<Activity>
{
    private static readonly string[] SensitiveKeySubstrings =
    [
        "authorization",
        "password",
        "token",
        "secret",
        "api_key",
        "apikey",
        "x-api-key",
        "cookie",
        "credential",
        "private_key",
        "matricule"
    ];

    public override void OnEnd(Activity data)
    {
        if (data is null)
        {
            return;
        }

        // Activity.Events cannot be removed once attached (for example Npgsql's NpgsqlActivitySource.SetException
        // unconditionally calls Activity.AddException(ex), which attaches an "exception" event whose
        // exception.message/stacktrace can contain PostgresException DETAIL row values).
        // Preserve spans carrying only tagless Npgsql "received-first-response" timing events (keeping normal
        // parameterized Npgsql SQL spans intact), and suppress any framework span carrying "exception" or any tagged/unrecognized event.
        if (!string.Equals(data.Source.Name, TunisiaEInvoicingTelemetry.ActivitySourceName, StringComparison.Ordinal) &&
            HasUnsafeEvent(data))
        {
            data.ActivityTraceFlags &= ~ActivityTraceFlags.Recorded;
            data.IsAllDataRequested = false;
            return;
        }

        foreach (var tag in data.TagObjects.ToArray())
        {
            if (ShouldDropTag(tag.Key))
            {
                data.SetTag(tag.Key, null);
                continue;
            }

            if (ShouldStripQueryFromTag(tag.Key) && tag.Value is string rawValue)
            {
                var scrubbed = StripQueryAndFragment(rawValue);
                if (!string.Equals(scrubbed, rawValue, StringComparison.Ordinal))
                {
                    data.SetTag(tag.Key, scrubbed);
                }
            }
        }

        // Preserve bounded error codes on domain spans, but drop arbitrary exception messages from framework spans.
        if (!string.Equals(data.Source.Name, TunisiaEInvoicingTelemetry.ActivitySourceName, StringComparison.Ordinal) &&
            data.Status == ActivityStatusCode.Error &&
            !string.IsNullOrEmpty(data.StatusDescription))
        {
            data.SetStatus(ActivityStatusCode.Error, string.Empty);
        }
    }

    private static bool HasUnsafeEvent(Activity activity)
    {
        foreach (var evt in activity.Events)
        {
            if (!string.Equals(evt.Name, "received-first-response", StringComparison.Ordinal) ||
                evt.Tags.Any())
            {
                return true;
            }
        }

        return false;
    }

    private static bool ShouldDropTag(string key)
    {
        if (string.Equals(key, "url.query", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("http.request.header.", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("http.response.header.", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("http.request.body", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("http.response.body", StringComparison.OrdinalIgnoreCase) ||
            key.StartsWith("exception.", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return SensitiveKeySubstrings.Any(s => key.Contains(s, StringComparison.OrdinalIgnoreCase));
    }

    private static bool ShouldStripQueryFromTag(string key) =>
        string.Equals(key, "url.full", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "http.url", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(key, "http.target", StringComparison.OrdinalIgnoreCase);

    private static string StripQueryAndFragment(string value)
    {
        var queryIdx = value.IndexOf('?');
        var fragmentIdx = value.IndexOf('#');

        var cutIdx = (queryIdx, fragmentIdx) switch
        {
            ( >= 0, >= 0) => Math.Min(queryIdx, fragmentIdx),
            ( >= 0, < 0) => queryIdx,
            ( < 0, >= 0) => fragmentIdx,
            _ => -1
        };

        return cutIdx >= 0 ? value[..cutIdx] : value;
    }
}
