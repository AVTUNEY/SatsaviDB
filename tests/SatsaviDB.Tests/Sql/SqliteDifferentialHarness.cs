using System;
using System.Collections.Generic;
using System.Globalization;
using Microsoft.Data.Sqlite;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

internal sealed class SqliteDifferentialHarness : IDisposable
{
    public SqliteDifferentialHarness()
    {
        SQLitePCL.Batteries_V2.Init();
        Satsavi = DbHelper.OpenTemporaryFile();
        Sqlite = new SqliteConnection("Data Source=:memory:");
        Sqlite.Open();
    }

    public SatsaviConnection Satsavi { get; }

    public SqliteConnection Sqlite { get; }

    public void Dispose()
    {
        Satsavi.Dispose();
        Sqlite.Dispose();
    }

    public void ExecBoth(params string[] statements)
    {
        foreach (string sql in statements)
        {
            DbHelper.Exec(Satsavi, sql);
            using var command = Sqlite.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
    }

    public void AssertSameRows(string sql)
    {
        List<string[]> expected = QuerySqlite(sql);
        List<string[]> actual = DbHelper.Query(Satsavi, sql);
        Assert.True(
            RowsEqual(expected, actual),
            $"Row mismatch for: {sql}{Environment.NewLine}sqlite:   {Format(expected)}{Environment.NewLine}satsavi:  {Format(actual)}");
    }

    public void AssertSameError(string sql, string expectedMessage)
    {
        string sqliteMessage = SqliteError(sql);
        Assert.Contains(expectedMessage, sqliteMessage, StringComparison.Ordinal);

        var error = Assert.Throws<SatsaviException>(() => DbHelper.Query(Satsavi, sql));
        Assert.Equal(expectedMessage, error.Message, ignoreCase: true);
        Assert.Equal(ResultCode.Error, error.ResultCode);
    }

    public void AssertBothFail(string sql)
    {
        SqliteError(sql);
        var error = Assert.Throws<SatsaviException>(() => DbHelper.Query(Satsavi, sql));
        Assert.Equal(ResultCode.Error, error.ResultCode);
    }

    public string SqliteError(string sql)
    {
        using var command = Sqlite.CreateCommand();
        command.CommandText = sql;
        var error = Assert.Throws<SqliteException>(() =>
        {
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
            }
        });
        return error.Message;
    }

    public List<string[]> QuerySqlite(string sql)
    {
        using var command = Sqlite.CreateCommand();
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

    private static bool RowsEqual(List<string[]> expected, List<string[]> actual)
    {
        if (expected.Count != actual.Count)
            return false;
        for (int i = 0; i < expected.Count; i++)
        {
            if (expected[i].Length != actual[i].Length)
                return false;
            for (int j = 0; j < expected[i].Length; j++)
            {
                if (!string.Equals(expected[i][j], actual[i][j], StringComparison.Ordinal))
                    return false;
            }
        }
        return true;
    }

    private static string Format(List<string[]> rows)
    {
        var parts = new List<string>(rows.Count);
        foreach (string[] row in rows)
            parts.Add("(" + string.Join("|", row) + ")");
        return string.Join(" ", parts);
    }

    private static string FormatSqliteValue(object? value)
    {
        return value switch
        {
            null or DBNull => "null",
            long integer => integer.ToString(CultureInfo.InvariantCulture),
            double real => DbHelper.FormatDouble(real),
            string text => text,
            byte[] => "(blob)",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null",
        };
    }
}
