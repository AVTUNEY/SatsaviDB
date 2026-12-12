using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Data.Sqlite;
using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class WalJournalModeSwitchTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _path;

    public WalJournalModeSwitchTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "switch.satsavi");
    }

    public void Dispose()
    {
        DbHelper.DeleteDirectoryRecursive(_tempDir);
    }

    [Theory]
    [InlineData("delete")]
    [InlineData("truncate")]
    public void LeavingWal_CheckpointsRemovesWalAndPersistsAcrossReopen(string mode)
    {
        using (SatsaviConnection connection = DbHelper.OpenFile(_path))
        {
            Assert.Equal("wal", DbHelper.Scalar(connection, "PRAGMA journal_mode=wal"));
            DbHelper.Exec(connection, "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT)");
            for (int i = 1; i <= 50; i++)
            {
                DbHelper.Exec(connection, $"INSERT INTO t VALUES({i}, 'row{i}')");
            }

            Assert.True(new FileInfo(_path + "-wal").Length > 32);

            Assert.Equal(mode, DbHelper.Scalar(connection, $"PRAGMA journal_mode={mode}"));
            Assert.Equal(mode, DbHelper.Scalar(connection, "PRAGMA journal_mode"));
            Assert.False(File.Exists(_path + "-wal"));

            DbHelper.Exec(connection, "INSERT INTO t VALUES(51, 'row51')");
            Assert.Equal(mode, DbHelper.Scalar(connection, "PRAGMA journal_mode"));
            Assert.False(File.Exists(_path + "-wal"));
            Assert.Equal("51", DbHelper.Scalar(connection, "SELECT count(*) FROM t"));
        }

        Assert.False(File.Exists(_path + "-wal"));

        using (SatsaviConnection reopened = DbHelper.OpenFile(_path))
        {
            Assert.Equal("delete", DbHelper.Scalar(reopened, "PRAGMA journal_mode"));
            Assert.Equal("51", DbHelper.Scalar(reopened, "SELECT count(*) FROM t"));
            Assert.Equal("row51", DbHelper.Scalar(reopened, "SELECT v FROM t WHERE id = 51"));
            Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
            DbHelper.Exec(reopened, "INSERT INTO t VALUES(52, 'row52')");
            Assert.False(File.Exists(_path + "-wal"));
        }
    }

    [Fact]
    public void LeavingWal_MatchesSqlitePragmaResults()
    {
        string sqlitePath = Path.Combine(_tempDir, "reference.sqlite");
        List<string?> expected = RunModeSequence(sql => SqliteScalar(sqlitePath, sql));
        List<string?> actual = RunModeSequence(SatsaviScalar);

        Assert.Equal(expected, actual);
        Assert.False(File.Exists(sqlitePath + "-wal"));
        Assert.False(File.Exists(_path + "-wal"));
    }

    [Fact]
    public void LeavingWal_WithAnotherOpenConnection_FailsBusyAndStaysInWal()
    {
        using SatsaviConnection connection = DbHelper.OpenFile(_path);
        connection.BusyTimeout = 0;
        DbHelper.Exec(connection, "PRAGMA journal_mode=wal");
        DbHelper.Exec(connection, "CREATE TABLE t(id INTEGER PRIMARY KEY)");
        DbHelper.Exec(connection, "INSERT INTO t VALUES(1)");

        using (SatsaviConnection other = DbHelper.OpenFile(_path))
        {
            Assert.Equal("1", DbHelper.Scalar(other, "SELECT count(*) FROM t"));

            SatsaviException error = Assert.Throws<SatsaviException>(
                () => DbHelper.Exec(connection, "PRAGMA journal_mode=delete"));
            Assert.Equal(ResultCode.Busy, error.ResultCode);
            Assert.Equal("wal", DbHelper.Scalar(connection, "PRAGMA journal_mode"));
            Assert.True(File.Exists(_path + "-wal"));

            DbHelper.Exec(other, "INSERT INTO t VALUES(2)");
            Assert.Equal("2", DbHelper.Scalar(connection, "SELECT count(*) FROM t"));
        }

        Assert.Equal("delete", DbHelper.Scalar(connection, "PRAGMA journal_mode=delete"));
        Assert.False(File.Exists(_path + "-wal"));
        Assert.Equal("2", DbHelper.Scalar(connection, "SELECT count(*) FROM t"));
    }

    [Fact]
    public void LeavingWal_InsideExplicitTransaction_FailsAndStaysInWal()
    {
        using SatsaviConnection connection = DbHelper.OpenFile(_path);
        DbHelper.Exec(connection, "PRAGMA journal_mode=wal");
        DbHelper.Exec(connection, "CREATE TABLE t(id INTEGER PRIMARY KEY)");
        DbHelper.Exec(connection, "BEGIN");
        DbHelper.Exec(connection, "INSERT INTO t VALUES(1)");

        Assert.Throws<SatsaviException>(() => DbHelper.Exec(connection, "PRAGMA journal_mode=delete"));

        DbHelper.Exec(connection, "COMMIT");
        Assert.Equal("wal", DbHelper.Scalar(connection, "PRAGMA journal_mode"));
        Assert.Equal("1", DbHelper.Scalar(connection, "SELECT count(*) FROM t"));
    }

    private static List<string?> RunModeSequence(Func<string, string?> scalar)
    {
        return new List<string?>
        {
            scalar("PRAGMA journal_mode=wal"),
            scalar("CREATE TABLE t(x)"),
            scalar("INSERT INTO t VALUES(1)"),
            scalar("PRAGMA journal_mode=delete"),
            scalar("PRAGMA journal_mode"),
            scalar("SELECT count(*) FROM t"),
        };
    }

    private string? SatsaviScalar(string sql)
    {
        using SatsaviConnection connection = DbHelper.OpenFile(_path);
        return DbHelper.Scalar(connection, sql);
    }

    private static string? SqliteScalar(string path, string sql)
    {
        SQLitePCL.Batteries_V2.Init();
        using SqliteConnection connection = new($"Data Source={path};Pooling=False");
        connection.Open();
        using SqliteCommand command = connection.CreateCommand();
        command.CommandText = sql;
        object? value = command.ExecuteScalar();
        return value?.ToString();
    }
}
