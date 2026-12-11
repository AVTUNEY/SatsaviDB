using System;
using System.IO;
using SatsaviDB;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class WalReaderCheckpointRaceTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _path;

    public WalReaderCheckpointRaceTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "race.satsavi");
    }

    public void Dispose()
    {
        DbHelper.DeleteDirectoryRecursive(_tempDir);
    }

    [Fact]
    public void TruncateCheckpointBetweenSnapshotRefreshAndReaderRegistration_ReaderSeesConsistentRows()
    {
        using SatsaviConnection writer = DbHelper.OpenFile(_path);
        writer.WalAutoCheckpoint = 0;
        Assert.Equal("wal", DbHelper.Scalar(writer, "PRAGMA journal_mode=wal"));
        DbHelper.Exec(writer, "CREATE TABLE small(x)");
        DbHelper.Exec(writer, "INSERT INTO small VALUES(1)");
        DbHelper.Exec(writer, "CREATE TABLE t(id INTEGER PRIMARY KEY, v TEXT)");
        InsertRows(writer, 1, 200);
        uint rootPage = uint.Parse(DbHelper.Scalar(writer,
            "SELECT rootpage FROM satsavi_master WHERE name = 't'")!);

        using SatsaviConnection reader = DbHelper.OpenFile(_path);
        reader.WalAutoCheckpoint = 0;
        Assert.Equal("1", DbHelper.Scalar(reader, "SELECT count(*) FROM small"));
        BTree readerTree = reader.Btree!;
        readerTree.ReleaseIdleReadSnapshot();

        Assert.Equal(ResultCode.OK, readerTree.AcquireStatementSnapshot());

        SatsaviCheckpointResult checkpoint = writer.Checkpoint(SatsaviCheckpointMode.Truncate);
        Assert.False(checkpoint.Busy);
        InsertRows(writer, 1001, 200);

        Assert.Equal(ResultCode.OK, readerTree.BeginTrans(0, out _));
        try
        {
            long rows = CountRows(readerTree, rootPage, out ResultCode scanRc);
            Assert.Equal(ResultCode.OK, scanRc);
            Assert.True(rows is 200 or 400, $"reader observed {rows} rows");
        }
        finally
        {
            readerTree.Commit();
        }

        Assert.Equal("400", DbHelper.Scalar(reader, "SELECT count(*) FROM t"));
        Assert.Equal("ok", DbHelper.Scalar(reader, "PRAGMA integrity_check"));
    }

    private static void InsertRows(SatsaviConnection connection, int start, int count)
    {
        DbHelper.Exec(connection, "BEGIN");
        for (int id = start; id < start + count; id++)
            DbHelper.Exec(connection, $"INSERT INTO t VALUES({id}, '{new string('r', 120)}')");
        DbHelper.Exec(connection, "COMMIT");
    }

    private static long CountRows(BTree tree, uint rootPage, out ResultCode rc)
    {
        rc = tree.OpenCursor(out BtCursor? cursor, rootPage, wrFlag: false, keyInfo: null);
        if (rc != ResultCode.OK || cursor == null) return -1;
        try
        {
            rc = cursor.First(out int empty);
            if (rc != ResultCode.OK || empty != 0) return 0;
            long rows = 0;
            while (!cursor.Eof())
            {
                rows++;
                rc = cursor.Next(0);
                if (rc != ResultCode.OK) return rows;
            }

            return rows;
        }
        finally
        {
            cursor.Close();
        }
    }
}
