using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Microsoft.Data.Sqlite;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

internal sealed class SqliteDifferentialPair : IDisposable
{
    private readonly string _directory;
    private readonly string _path;
    private readonly SqliteConnection _sqlite = new("Data Source=:memory:");

    public SqliteDifferentialPair()
    {
        SQLitePCL.Batteries_V2.Init();
        _directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_directory);
        _path = Path.Combine(_directory, "test.satsavi");
        Satsavi = DbHelper.OpenFile(_path);
        _sqlite.Open();
    }

    public SatsaviConnection Satsavi { get; private set; }

    public void Dispose()
    {
        Satsavi.Dispose();
        _sqlite.Dispose();
        DbHelper.DeleteDirectoryRecursive(_directory);
    }

    public void Exec(params string[] statements)
    {
        foreach (string sql in statements)
        {
            DbHelper.Exec(Satsavi, sql);
            using var command = _sqlite.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }
    }

    public void ExecWithParameter(string sql, object? parameter)
    {
        using (var command = Satsavi.CreateCommand())
        {
            command.CommandText = sql;
            if (sql.Contains("?1", StringComparison.Ordinal))
                command.Parameters.AddWithValue("?1", parameter);
            command.ExecuteNonQuery();
        }

        using var expected = _sqlite.CreateCommand();
        expected.CommandText = sql;
        if (sql.Contains("?1", StringComparison.Ordinal))
            expected.Parameters.AddWithValue("?1", parameter ?? DBNull.Value);
        expected.ExecuteNonQuery();
    }

    public void Reopen()
    {
        Satsavi.Dispose();
        Satsavi = DbHelper.OpenFile(_path);
    }

    public List<string[]> QuerySatsavi(string sql) => DbHelper.Query(Satsavi, sql);

    public void AssertSameRows(string sql)
    {
        var expected = QuerySqlite(sql);
        var actual = DbHelper.Query(Satsavi, sql);
        Assert.True(
            RowsEqual(expected, actual),
            $"{sql}{Environment.NewLine}sqlite : {Format(expected)}{Environment.NewLine}satsavi: {Format(actual)}");
    }

    public void AssertSameRows(string sql, object? parameter)
    {
        var expected = QuerySqlite(sql, parameter);
        var actual = QuerySatsavi(sql, parameter);
        Assert.True(
            RowsEqual(expected, actual),
            $"{sql} [?1={parameter ?? "NULL"}]{Environment.NewLine}sqlite : {Format(expected)}{Environment.NewLine}satsavi: {Format(actual)}");
    }

    public List<string[]> QuerySatsavi(string sql, object? parameter)
    {
        using var command = Satsavi.CreateCommand();
        command.CommandText = sql;
        command.Parameters.AddWithValue("?1", parameter);
        command.Prepare();

        var rows = new List<string[]>();
        using var reader = command.ExecuteReader();
        while (reader.Read())
        {
            var columns = new string[reader.FieldCount];
            for (int i = 0; i < reader.FieldCount; i++)
            {
                columns[i] = reader.GetColumnType(i) switch
                {
                    ColumnType.Null => "null",
                    ColumnType.Integer => reader.GetInt64(i).ToString(CultureInfo.InvariantCulture),
                    ColumnType.Float => FormatDouble(reader.GetDouble(i)),
                    ColumnType.Text => reader.GetString(i) ?? "null",
                    ColumnType.Blob => "(blob)",
                    _ => "null",
                };
            }
            rows.Add(columns);
        }
        return rows;
    }

    public void AssertSameRowsUnordered(string sql)
    {
        var expected = QuerySqlite(sql).Select(r => string.Join("\u001f", r)).OrderBy(r => r, StringComparer.Ordinal).ToList();
        var actual = DbHelper.Query(Satsavi, sql).Select(r => string.Join("\u001f", r)).OrderBy(r => r, StringComparer.Ordinal).ToList();
        Assert.True(
            expected.SequenceEqual(actual, StringComparer.Ordinal),
            $"{sql}{Environment.NewLine}sqlite : {string.Join(" | ", expected)}{Environment.NewLine}satsavi: {string.Join(" | ", actual)}");
    }

    public void AssertIntegrityOk()
    {
        Assert.Equal("ok", DbHelper.Scalar(Satsavi, "PRAGMA integrity_check"));
    }

    public List<string[]> QuerySqlite(string sql) => QuerySqlite(sql, null, bindParameter: false);

    public List<string[]> QuerySqlite(string sql, object? parameter, bool bindParameter = true)
    {
        using var command = _sqlite.CreateCommand();
        command.CommandText = sql;
        if (bindParameter)
            command.Parameters.AddWithValue("?1", parameter ?? DBNull.Value);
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

    public static bool RowsEqual(List<string[]> expected, List<string[]> actual)
    {
        if (expected.Count != actual.Count)
            return false;
        for (int i = 0; i < expected.Count; i++)
        {
            if (!expected[i].SequenceEqual(actual[i], StringComparer.Ordinal))
                return false;
        }
        return true;
    }

    public static string Format(List<string[]> rows)
        => string.Join(" | ", rows.Select(r => string.Join(",", r)));

    private static string FormatSqliteValue(object? value)
    {
        return value switch
        {
            null or DBNull => "null",
            long integer => integer.ToString(CultureInfo.InvariantCulture),
            int integer => integer.ToString(CultureInfo.InvariantCulture),
            double real => FormatDouble(real),
            string text => text,
            byte[] => "(blob)",
            _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "null",
        };
    }

    private static string FormatDouble(double value)
    {
        if (double.IsInfinity(value))
            return value > 0 ? "Inf" : "-Inf";
        if (double.IsNaN(value))
            return "NaN";

        string text = value.ToString("G15", CultureInfo.InvariantCulture);
        if (!text.Contains('.') && !text.Contains('E') && !text.Contains('e') &&
            !text.Contains('N') && !text.Contains('I'))
            text += ".0";
        return text;
    }
}
