namespace TunisiaEInvoicing.Api.Logging;

using System;
using System.Globalization;
using System.Text.RegularExpressions;
using Npgsql;
using Serilog.Events;

/// <summary>
/// Filters out EF Core's harmless first-migration check error
/// (<c>SELECT "MigrationId", "ProductVersion" FROM "&lt;module&gt;"."__EFMigrationsHistory"</c> when the table
/// does not exist yet on a clean database) while keeping all other database errors visible in structured logs.
/// </summary>
public static partial class MigrationLogFilter
{
    private const string EfCommandCategory = "Microsoft.EntityFrameworkCore.Database.Command";
    private const int EfRelationalCommandErrorEventId = 20102;

    [GeneratedRegex(
        @"SELECT\s+""MigrationId"",\s*""ProductVersion""\s+FROM\s+""?(?:invoicing|taxation|audit|identity|submission)""?\.""__EFMigrationsHistory""",
        RegexOptions.Singleline | RegexOptions.CultureInvariant)]
    private static partial Regex InitialMigrationsHistoryProbeSqlRegex();

    public static bool IsHarmlessInitialMigrationsHistoryMissingError(LogEvent logEvent)
    {
        ArgumentNullException.ThrowIfNull(logEvent);

        if (logEvent.Level != LogEventLevel.Error)
        {
            return false;
        }

        if (!logEvent.Properties.TryGetValue("SourceContext", out var sourceContextProperty) ||
            sourceContextProperty is not ScalarValue { Value: string sourceContext } ||
            !string.Equals(sourceContext, EfCommandCategory, StringComparison.Ordinal))
        {
            return false;
        }

        // If an exception is attached (synthetic or adapter-enriched), only suppress explicit 42P01 UndefinedTable.
        if (logEvent.Exception is not null)
        {
            if (!TryFindPostgresException(logEvent.Exception, out var pgEx) ||
                !string.Equals(pgEx.SqlState, PostgresErrorCodes.UndefinedTable, StringComparison.Ordinal))
            {
                return false;
            }
        }
        else if (!IsEfCommandErrorEvent(logEvent))
        {
            return false;
        }

        var commandText = TryGetCommandText(logEvent) ?? logEvent.RenderMessage(CultureInfo.InvariantCulture);
        return InitialMigrationsHistoryProbeSqlRegex().IsMatch(commandText);
    }

    private static bool IsEfCommandErrorEvent(LogEvent logEvent)
    {
        if (logEvent.MessageTemplate.Text.StartsWith("Failed executing DbCommand", StringComparison.Ordinal))
        {
            return true;
        }

        if (logEvent.Properties.TryGetValue("EventId", out var eventIdVal) &&
            eventIdVal is StructureValue structure)
        {
            foreach (var prop in structure.Properties)
            {
                if (string.Equals(prop.Name, "Id", StringComparison.Ordinal) &&
                    prop.Value is ScalarValue { Value: int id } &&
                    id == EfRelationalCommandErrorEventId)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string? TryGetCommandText(LogEvent logEvent)
    {
        if (logEvent.Properties.TryGetValue("commandText", out var prop) &&
            prop is ScalarValue { Value: string text })
        {
            return text;
        }

        if (logEvent.Properties.TryGetValue("CommandText", out prop) &&
            prop is ScalarValue { Value: string upperText })
        {
            return upperText;
        }

        return null;
    }

    private static bool TryFindPostgresException(Exception exception, out PostgresException pgException)
    {
        var current = exception;
        while (current is not null)
        {
            if (current is PostgresException pg)
            {
                pgException = pg;
                return true;
            }

            current = current.InnerException;
        }

        pgException = null!;
        return false;
    }
}
