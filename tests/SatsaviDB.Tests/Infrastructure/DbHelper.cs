using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using SatsaviDB;
using SatsaviDB.Compiler;
using SatsaviDB.Execution;
using Xunit;

namespace SatsaviDB.Tests;

internal static class DbHelper
{
    public static SatsaviConnection OpenTemporaryFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        var conn = new SatsaviConnection(Path.Combine(directory, "test.satsavi"))
        {
            DeleteFilesOnDispose = true,
        };
        conn.Open();
        return conn;
    }

    public static SatsaviConnection OpenFile(string path)
    {
        var dir = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
            Directory.CreateDirectory(dir);

        var conn = new SatsaviConnection(path);
        conn.Open();
        return conn;
    }

    public static (SatsaviConnection conn, string tempDir) OpenFileInTempDirectory()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(tempDir);
        var dbPath = Path.Combine(tempDir, "test.satsavi");
        var conn = OpenFile(dbPath);
        return (conn, tempDir);
    }

    public static void DeleteDirectoryRecursive(string path, int retries = 3)
    {
        if (!Directory.Exists(path))
            return;

        for (int attempt = 0; attempt < retries; attempt++)
        {
            try
            {
                Directory.Delete(path, recursive: true);
                return;
            }
            catch (IOException) when (attempt < retries - 1)
            {
                System.Threading.Thread.Sleep(100);
            }
        }

        try { Directory.Delete(path, recursive: true); }
        catch { }
    }

    public static void Exec(SatsaviConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public static string? Scalar(SatsaviConnection conn, string sql)
    {
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var rdr = cmd.ExecuteReader();
        if (!rdr.Read()) return null;
        return FormatColumnValue(rdr, 0);
    }

    public static List<string[]> Query(SatsaviConnection conn, string sql)
    {
        var rows = new List<string[]>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var rdr = cmd.ExecuteReader();
        int n = rdr.FieldCount;
        while (rdr.Read())
        {
            var cols = new string[n];
            for (var i = 0; i < n; i++)
            {
                cols[i] = rdr.GetColumnType(i) switch
                {
                    ColumnType.Null    => "null",
                    ColumnType.Integer => rdr.GetInt64(i).ToString(),
                    ColumnType.Float   => FormatDouble(rdr.GetDouble(i)),
                    ColumnType.Text    => rdr.GetString(i) ?? "null",
                    ColumnType.Blob    => "(blob)",
                    _                  => "null",
                };
            }
            rows.Add(cols);
        }
        return rows;
    }

    public static List<string> Column(SatsaviConnection conn, string sql, int col = 0)
    {
        var rows = new List<string>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var rdr = cmd.ExecuteReader();
        while (rdr.Read())
            rows.Add(FormatColumnValue(rdr, col) ?? "null");
        return rows;
    }

    public static List<string> ColumnTimeout(SatsaviConnection conn, string sql, int col = 0, int ms = 3000)
    {
        List<string>? result = null;
        Exception? ex = null;
        var t = Task.Run(() =>
        {
            try { result = Column(conn, sql, col); }
            catch (Exception e) { ex = e; }
        });
        if (!t.Wait(ms)) throw new TimeoutException($"Query timed out: {sql}");
        if (ex != null) throw ex;
        return result!;
    }

    public static string? ScalarTimeout(SatsaviConnection conn, string sql, int ms = 3000)
    {
        string? result = null;
        Exception? ex = null;
        var t = Task.Run(() =>
        {
            try { result = Scalar(conn, sql); }
            catch (Exception e) { ex = e; }
        });
        if (!t.Wait(ms)) throw new TimeoutException($"Query timed out: {sql}");
        if (ex != null) throw ex;
        return result;
    }

    private static string? FormatColumnValue(SatsaviDataReader rdr, int col)
    {
        return rdr.GetColumnType(col) switch
        {
            ColumnType.Null => null,
            ColumnType.Integer => rdr.GetInt64(col).ToString(CultureInfo.InvariantCulture),
            ColumnType.Float => FormatDouble(rdr.GetDouble(col)),
            ColumnType.Text => rdr.GetString(col),
            ColumnType.Blob => "(blob)",
            _ => rdr.GetValue(col)?.ToString(),
        };
    }

    internal static string FormatDouble(double value)
    {
        if (double.IsInfinity(value))
            return value > 0 ? "Inf" : "-Inf";
        if (double.IsNaN(value))
            return "NaN";

        var text = value.ToString("G15", CultureInfo.InvariantCulture);
        if (!text.Contains('.') && !text.Contains('E') && !text.Contains('e') &&
            !text.Contains('N') && !text.Contains('I'))
            text += ".0";
        return text;
    }
}
