using System;
using System.IO;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class VdbeHotPathTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public VdbeHotPathTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_VdbeHotPath_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _conn = DbHelper.OpenFile(Path.Combine(_tempDir, "test.satsavi"));
        DbHelper.Exec(_conn, "CREATE TABLE items(id INTEGER PRIMARY KEY, category INTEGER, name TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO items VALUES (1, 10, 'one')");
        DbHelper.Exec(_conn, "INSERT INTO items VALUES (2, 20, 'two')");
        DbHelper.Exec(_conn, "INSERT INTO items VALUES (3, 30, 'three')");
    }

    public void Dispose()
    {
        _conn.Dispose();
        DbHelper.DeleteDirectoryRecursive(_tempDir);
    }

    [Fact]
    public void ReaderReadWithoutColumnAccess_AdvancesEveryResultRow()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT id, category, name FROM items ORDER BY id";
        using var reader = cmd.ExecuteReader();

        var count = 0;
        while (reader.Read())
            count++;

        Assert.Equal(3, count);
        Assert.Equal("60", DbHelper.Scalar(_conn, "SELECT SUM(category) FROM items"));
    }

    [Fact]
    public void ReaderColumnCaches_AreInvalidatedBetweenRows()
    {
        using var cmd = _conn.CreateCommand();
        cmd.CommandText = "SELECT id, name FROM items ORDER BY id";
        using var reader = cmd.ExecuteReader();

        Assert.True(reader.Read());
        Assert.Equal(1, reader.GetInt64(0));
        Assert.Equal("one", reader.GetString(1));
        Assert.Equal("one", reader.GetString(1));

        Assert.True(reader.Read());
        Assert.Equal(2, reader.GetInt64(0));
        Assert.Equal("two", reader.GetString(1));
    }

    [Fact]
    public void ReaderGetBytes_CopiesBlobIntoCallerOwnedBufferInChunks()
    {
        byte[] payload = Enumerable.Range(0, 257).Select(static i => (byte)i).ToArray();
        DbHelper.Exec(_conn, "CREATE TABLE blobs(id INTEGER PRIMARY KEY, payload BLOB)");
        using (var insert = _conn.CreateCommand())
        {
            insert.CommandText = "INSERT INTO blobs VALUES (?1, ?2)";
            insert.Parameters.AddWithValue("?1", 1);
            insert.Parameters.AddWithValue("?2", payload);
            Assert.Equal(1, insert.ExecuteNonQuery());
        }

        using var command = _conn.CreateCommand();
        command.CommandText = "SELECT payload FROM blobs WHERE id = 1";
        using var reader = command.ExecuteReader();
        Assert.True(reader.Read());
        Assert.Equal(payload.Length, reader.GetBlobLength(0));

        byte[] actual = new byte[payload.Length];
        Assert.Equal(100, reader.GetBytes(0, actual.AsSpan(0, 100)));
        Assert.Equal(157, reader.GetBytes(0, 100, actual.AsSpan(100)));
        Assert.Equal(0, reader.GetBytes(0, payload.Length, actual));
        Assert.Equal(payload, actual);
        Assert.Throws<ArgumentOutOfRangeException>(() => reader.GetBytes(0, -1, actual));
    }

    [Fact]
    public void ReaderGetBytes_NullAndEmptyValuesReturnZero()
    {
        DbHelper.Exec(_conn, "CREATE TABLE blob_edges(id INTEGER PRIMARY KEY, payload BLOB)");
        using var command = _conn.CreateCommand();
        command.CommandText = "SELECT payload FROM blob_edges WHERE id = ?1";
        var id = command.Parameters.AddWithValue("?1", 1);

        DbHelper.Exec(_conn, "INSERT INTO blob_edges VALUES (1, NULL)");
        using (var reader = command.ExecuteReader())
        {
            Assert.True(reader.Read());
            Assert.True(reader.IsDBNull(0));
            Assert.Equal(0, reader.GetBlobLength(0));
            Assert.Equal(0, reader.GetBytes(0, new byte[8]));
        }

        id.Value = 2;
        using (var insert = _conn.CreateCommand())
        {
            insert.CommandText = "INSERT INTO blob_edges VALUES (?1, ?2)";
            insert.Parameters.AddWithValue("?1", 2);
            insert.Parameters.AddWithValue("?2", Array.Empty<byte>());
            insert.ExecuteNonQuery();
        }

        using (var reader = command.ExecuteReader())
        {
            Assert.True(reader.Read());
            Assert.False(reader.IsDBNull(0));
            Assert.Equal(0, reader.GetBlobLength(0));
            Assert.Equal(0, reader.GetBytes(0, new byte[8]));
        }
    }

    [Fact]
    public void PreparedIndexedInsert_ReusesPersistentBtreeCursors()
    {
        DbHelper.Exec(_conn, "CREATE INDEX ix_items_category ON items(category)");
        DbHelper.Exec(_conn, "BEGIN IMMEDIATE");

        using var insert = _conn.CreateCommand();
        insert.CommandText = "INSERT INTO items VALUES (?1, ?2, ?3)";
        insert.Prepare();
        var id = insert.Parameters.AddWithValue("?1", 0L);
        var category = insert.Parameters.AddWithValue("?2", 0L);
        var name = insert.Parameters.AddWithValue("?3", string.Empty);

        int cursorCountAfterFirstInsert = 0;
        for (int i = 4; i <= 253; i++)
        {
            id.SetInt64(i);
            category.SetInt64(i % 17);
            name.SetText($"item-{i:D3}");
            Assert.Equal(1, insert.ExecuteNonQuery());

            if (i == 4)
                cursorCountAfterFirstInsert = CountActiveCursors();
        }

        Assert.Equal(cursorCountAfterFirstInsert, CountActiveCursors());
        DbHelper.Exec(_conn, "COMMIT");
        Assert.Equal("253", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM items"));
        Assert.Equal("16", DbHelper.Scalar(_conn,
            "SELECT COUNT(*) FROM items WHERE category = 10"));
    }

    private int CountActiveCursors()
    {
        int count = 0;
        var cursor = _conn.Btree!.Bt!.Cursors;
        while (cursor != null)
        {
            count++;
            cursor = cursor.Next;
        }

        return count;
    }
}
