using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SatsaviDB;
using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

internal static class DbHelper
{
    public static SatsaviConnection OpenMemory()
    {
        var conn = new SatsaviConnection(":memory:");
        conn.Open();
        return conn;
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
        return rdr.IsDBNull(0) ? null : rdr.GetValue(0)?.ToString();
    }

    public static List<string[]> Query(SatsaviConnection conn, string sql)
    {
        var rows = new List<string[]>();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = sql;
        using var rdr = cmd.ExecuteReader();
        while (rdr.Read())
        {
            var cols = new string[rdr.FieldCount];
            for (var i = 0; i < rdr.FieldCount; i++)
                cols[i] = rdr.IsDBNull(i) ? "null" : (rdr.GetValue(i)?.ToString() ?? "null");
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
            rows.Add(rdr.IsDBNull(col) ? "null" : (rdr.GetValue(col)?.ToString() ?? "null"));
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
}

