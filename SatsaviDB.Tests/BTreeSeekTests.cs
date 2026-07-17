using System;
using System.Collections.Generic;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public class BTreeSeekTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public BTreeSeekTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void Seek_Sequential100k_AllRowsFound()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER);");
        DbHelper.Exec(_conn, "BEGIN");
        for (int i = 0; i < 100000; i++)
            DbHelper.Exec(_conn, $"INSERT INTO t VALUES({i},{i * 3});");
        DbHelper.Exec(_conn, "COMMIT");

        for (int id = 0; id < 100000; id++)
        {
            var v = DbHelper.Scalar(_conn, "SELECT v FROM t WHERE id = " + id);
            Assert.NotNull(v);
            Assert.Equal((long)id * 3, Convert.ToInt64(v));
        }
    }

    [Fact]
    public void Seek_Reverse20k_AllRowsFound()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER);");
        DbHelper.Exec(_conn, "BEGIN");
        for (int i = 20000 - 1; i >= 0; i--)
            DbHelper.Exec(_conn, $"INSERT INTO t VALUES({i},{i * 7});");
        DbHelper.Exec(_conn, "COMMIT");

        for (int id = 0; id < 20000; id++)
        {
            var v = DbHelper.Scalar(_conn, "SELECT v FROM t WHERE id = " + id);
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

        for (int i = ids.Length - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (ids[i], ids[j]) = (ids[j], ids[i]);
        }

        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER);");
        DbHelper.Exec(_conn, "BEGIN");
        foreach (var id in ids)
            DbHelper.Exec(_conn, $"INSERT INTO t VALUES({id},{id * 11});");
        DbHelper.Exec(_conn, "COMMIT");

        foreach (var id in ids)
        {
            var v = DbHelper.Scalar(_conn, "SELECT v FROM t WHERE id = " + id);
            Assert.NotNull(v);
            Assert.Equal((long)id * 11, Convert.ToInt64(v));
        }
    }

    [Fact]
    public void SparseInterleavedRowids_PreserveBTreeOrder()
    {
        DbHelper.Exec(_conn, "CREATE TABLE sparse(id INTEGER PRIMARY KEY, v INTEGER)");
        DbHelper.Exec(_conn, "BEGIN");
        for (int row = 0; row < 100; row++)
        {
            for (int writer = 0; writer < 8; writer++)
            {
                long id = writer * 1_000_000_000L + row + 1;
                DbHelper.Exec(_conn, $"INSERT INTO sparse VALUES({id}, {writer})");
            }
        }
        DbHelper.Exec(_conn, "COMMIT");

        Assert.Equal("800", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM sparse"));
        Assert.Equal("ok", DbHelper.Scalar(_conn, "PRAGMA integrity_check"));
    }

    [Fact]
    public void Seek_PreviouslyMissingRowids_Found()
    {
        DbHelper.Exec(_conn, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER);");
        DbHelper.Exec(_conn, "BEGIN");
        for (int i = 0; i < 100000; i++)
            DbHelper.Exec(_conn, $"INSERT INTO t VALUES({i},{i});");
        DbHelper.Exec(_conn, "COMMIT");

        int[] regressionIds = {
            183, 523, 1203, 2393, 4943, 9873, 18862, 35722, 35858, 36130,
            36674, 37626, 39530, 43474, 51226, 66866, 67138, 67682, 68770, 70810
        };
        foreach (var id in regressionIds)
        {
            var v = DbHelper.Scalar(_conn, "SELECT v FROM t WHERE id = " + id);
            Assert.NotNull(v);
            Assert.Equal((long)id, Convert.ToInt64(v));
        }
    }

    [Fact]
    public void RangeSeek_AcrossPageBoundary_FindsFirstGreaterRowid()
    {
        DbHelper.Exec(_conn, "CREATE TABLE range_seek(id INTEGER PRIMARY KEY, v INTEGER);");
        DbHelper.Exec(_conn, "BEGIN");
        for (int i = 1; i <= 1000; i++)
            DbHelper.Exec(_conn, $"INSERT INTO range_seek VALUES({i},{i});");
        for (int i = 1; i <= 500; i++)
            DbHelper.Exec(_conn, $"INSERT INTO range_seek VALUES({10000 + i},{i});");
        DbHelper.Exec(_conn, "COMMIT");

        Assert.Equal("10001", DbHelper.Scalar(_conn, "SELECT id FROM range_seek WHERE id > 10000 ORDER BY id LIMIT 1"));
        Assert.Equal("500", DbHelper.Scalar(_conn, "SELECT count(*) FROM range_seek WHERE id > 10000"));
    }

    [Fact]
    public void UpdateAtPosition_DoesNotRepeatTableSeek()
    {
        DbHelper.Exec(_conn, "CREATE TABLE positioned_update(id INTEGER PRIMARY KEY, category INTEGER, value INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_positioned_update_category ON positioned_update(category)");
        DbHelper.Exec(_conn, "INSERT INTO positioned_update VALUES (1, 7, 10), (2, 7, 20), (3, 8, 30)");

        ulong seeksBefore = _conn.Btree!.SeekCount;
        DbHelper.Exec(_conn, "UPDATE positioned_update SET value = value + 1 WHERE category = 7");

        Assert.Equal(seeksBefore, _conn.Btree.SeekCount);
        Assert.Equal(["11", "21"],
            DbHelper.Column(_conn, "SELECT value FROM positioned_update WHERE category = 7 ORDER BY id"));
    }
}
