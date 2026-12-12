using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

internal static class SqliteScriptDifferential
{
    private static readonly Regex SqliteMessage = new(@"^SQLite Error \d+: '(?<message>.*)'\.?$", RegexOptions.Singleline);

    public static void AssertSameTranscript(params string[] statements)
        => AssertSameTranscriptInMode(null, statements);

    public static void AssertSameTranscriptInMode(string? journalMode, params string[] statements)
    {
        using var harness = new SqliteDifferentialHarness();
        if (journalMode != null)
            DbHelper.Exec(harness.Satsavi, $"PRAGMA journal_mode={journalMode}");
        AssertSameTranscriptOn(harness, statements);
    }

    public static void AssertSameTranscriptOn(SqliteDifferentialHarness harness, params string[] statements)
    {
        var expected = new StringBuilder();
        var actual = new StringBuilder();
        foreach (string sql in statements)
        {
            expected.Append(sql).Append(" => ").AppendLine(RunSqlite(harness.Sqlite, sql));
            actual.Append(sql).Append(" => ").AppendLine(RunSatsavi(harness.Satsavi, sql));
        }

        Assert.Equal(expected.ToString(), actual.ToString(), ignoreCase: true);
    }

    public static string RunSqlite(SqliteConnection connection, string sql)
    {
        try
        {
            return FormatRows(QuerySqlite(connection, sql));
        }
        catch (SqliteException exception)
        {
            Match match = SqliteMessage.Match(exception.Message);
            string message = match.Success ? match.Groups["message"].Value : exception.Message;
            return $"error {exception.SqliteErrorCode}/{exception.SqliteExtendedErrorCode}: {message}";
        }
    }

    public static string RunSatsavi(SatsaviConnection connection, string sql)
    {
        try
        {
            return FormatRows(DbHelper.Query(connection, sql));
        }
        catch (SatsaviException exception)
        {
            int extended = exception.SatsaviExtendedErrorCode != 0
                ? exception.SatsaviExtendedErrorCode
                : exception.SatsaviErrorCode;
            return $"error {exception.SatsaviErrorCode}/{extended}: {exception.Message}";
        }
    }

    private static List<string[]> QuerySqlite(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        var rows = new List<string[]>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var columns = new string[reader.FieldCount];
            for (int i = 0; i < reader.FieldCount; i++)
                columns[i] = FormatSqliteValue(reader.GetValue(i));
            rows.Add(columns);
        }
        return rows;
    }

    private static string FormatRows(List<string[]> rows)
    {
        var parts = new List<string>(rows.Count);
        foreach (string[] row in rows)
            parts.Add("(" + string.Join("|", row) + ")");
        return "[" + string.Join(" ", parts) + "]";
    }

    private static string FormatSqliteValue(object? value)
    {
        return value switch
        {
            null or DBNull => "null",
            long integer => integer.ToString(System.Globalization.CultureInfo.InvariantCulture),
            double real => DbHelper.FormatDouble(real),
            string text => text,
            byte[] => "(blob)",
            _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture) ?? "null",
        };
    }
}
