using System;
using System.Collections.Generic;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public class BTreeSeekTests
{
    [Fact]
    public void Seek_Sequential100k_AllRowsFound()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER);");
        DbHelper.Exec(conn, "BEGIN");
        for (int i = 0; i < 100000; i++)
            DbHelper.Exec(conn, $"INSERT INTO t VALUES({i},{i * 3});");
        DbHelper.Exec(conn, "COMMIT");

        for (int id = 0; id < 100000; id++)
        {
            var v = DbHelper.Scalar(conn, "SELECT v FROM t WHERE id = " + id);
            Assert.NotNull(v);
            Assert.Equal((long)id * 3, Convert.ToInt64(v));
        }
    }

    [Fact]
    public void Seek_Reverse20k_AllRowsFound()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER);");
        DbHelper.Exec(conn, "BEGIN");
        for (int i = 20000 - 1; i >= 0; i--)
            DbHelper.Exec(conn, $"INSERT INTO t VALUES({i},{i * 7});");
        DbHelper.Exec(conn, "COMMIT");

        for (int id = 0; id < 20000; id++)
        {
            var v = DbHelper.Scalar(conn, "SELECT v FROM t WHERE id = " + id);
            Assert.NotNull(v);
            Assert.Equal((long)id * 7, Convert.ToInt64(v));
        }
    }

    [Fact]
    public void Seek_Random20k_AllRowsFound()
    {
        var rng = new Random(0xC0FFEE);
        var ids = new int[20000];
        for (int i = 0; i < ids.Length; i++) ids[i] = i;
        // Fisher-Yates shuffle.
        for (int i = ids.Length - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (ids[i], ids[j]) = (ids[j], ids[i]);
        }

        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER);");
        DbHelper.Exec(conn, "BEGIN");
        foreach (var id in ids)
            DbHelper.Exec(conn, $"INSERT INTO t VALUES({id},{id * 11});");
        DbHelper.Exec(conn, "COMMIT");

        foreach (var id in ids)
        {
            var v = DbHelper.Scalar(conn, "SELECT v FROM t WHERE id = " + id);
            Assert.NotNull(v);
            Assert.Equal((long)id * 11, Convert.ToInt64(v));
        }
    }

    [Fact]
    public void Seek_PreviouslyMissingRowids_Found()
    {
        using var conn = DbHelper.OpenMemory();
        DbHelper.Exec(conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER);");
        DbHelper.Exec(conn, "BEGIN");
        for (int i = 0; i < 100000; i++)
            DbHelper.Exec(conn, $"INSERT INTO t VALUES({i},{i});");
        DbHelper.Exec(conn, "COMMIT");

        int[] regressionIds = {
            183, 523, 1203, 2393, 4943, 9873, 18862, 35722, 35858, 36130,
            36674, 37626, 39530, 43474, 51226, 66866, 67138, 67682, 68770, 70810
        };
        foreach (var id in regressionIds)
        {
            var v = DbHelper.Scalar(conn, "SELECT v FROM t WHERE id = " + id);
            Assert.NotNull(v);
            Assert.Equal((long)id, Convert.ToInt64(v));
        }
    }
}
