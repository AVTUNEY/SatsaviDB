using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SatsaviDB;
using SatsaviDB.Storage;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class VarIntRoundTripTests : IDisposable
{
    private readonly string _tempDir;

    public VarIntRoundTripTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        DbHelper.DeleteDirectoryRecursive(_tempDir);
    }

    public static IEnumerable<object[]> BoundaryValueData()
        => BoundaryValues().Select(value => new object[] { value });

    [Theory]
    [MemberData(nameof(BoundaryValueData))]
    public void WriteVarInt_RoundTripsThroughReadVarInt64(long value)
    {
        byte[] buffer = new byte[16];
        int written = BTree.WriteVarInt(buffer, unchecked((ulong)value));

        (ulong decoded, int consumed) = BTree.ReadVarInt64(buffer, 0);

        Assert.Equal(value, unchecked((long)decoded));
        Assert.Equal(written, consumed);
        Assert.Equal(ExpectedSqliteVarIntLength(unchecked((ulong)value)), written);
    }

    [Fact]
    public void WriteVarInt_NineByteFormKeepsLowEightBitsInLastByte()
    {
        byte[] buffer = new byte[9];
        int written = BTree.WriteVarInt(buffer, ulong.MaxValue);

        Assert.Equal(9, written);
        Assert.All(buffer, b => Assert.Equal(0xFF, b));

        written = BTree.WriteVarInt(buffer, 1UL << 56);

        Assert.Equal(9, written);
        Assert.Equal(new byte[] { 0x80, 0xC0, 0x80, 0x80, 0x80, 0x80, 0x80, 0x80, 0x00 }, buffer);
    }

    [Fact]
    public void IntegerPrimaryKey_BoundaryRowids_RoundTripAcrossReopen()
    {
        string path = Path.Combine(_tempDir, "rowids.satsavi");
        long[] values = BoundaryValues().ToArray();

        using (SatsaviConnection connection = DbHelper.OpenFile(path))
        {
            DbHelper.Exec(connection, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER, tag TEXT)");
            DbHelper.Exec(connection, "CREATE INDEX t_v ON t(v)");
            DbHelper.Exec(connection, "BEGIN");
            foreach (long value in values)
            {
                InsertRow(connection, value);
            }

            DbHelper.Exec(connection, "COMMIT");
            AssertRowsRoundTrip(connection, values);
        }

        using (SatsaviConnection reopened = DbHelper.OpenFile(path))
        {
            AssertRowsRoundTrip(reopened, values);
        }
    }

    [Fact]
    public void IntegerPrimaryKey_BoundaryRowids_SurviveInteriorPageSplits()
    {
        string path = Path.Combine(_tempDir, "split.satsavi");
        long[] values = BoundaryValues().ToArray();
        string padding = new('x', 600);

        using (SatsaviConnection connection = DbHelper.OpenFile(path))
        {
            DbHelper.Exec(connection, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER, tag TEXT)");
            DbHelper.Exec(connection, "CREATE INDEX t_v ON t(v)");
            DbHelper.Exec(connection, "BEGIN");
            foreach (long value in values)
            {
                InsertRow(connection, value, padding);
            }

            DbHelper.Exec(connection, "COMMIT");
        }

        using (SatsaviConnection reopened = DbHelper.OpenFile(path))
        {
            AssertRowsRoundTrip(reopened, values);
        }
    }

    [Fact]
    public void MemoryDatabase_BoundaryRowids_RoundTrip()
    {
        long[] values = BoundaryValues().ToArray();
        using SatsaviConnection connection = new(":memory:");
        connection.Open();
        DbHelper.Exec(connection, "CREATE TABLE t(id INTEGER PRIMARY KEY, v INTEGER, tag TEXT)");
        DbHelper.Exec(connection, "CREATE INDEX t_v ON t(v)");
        foreach (long value in values)
        {
            InsertRow(connection, value);
        }

        AssertRowsRoundTrip(connection, values);
    }

    private static void InsertRow(SatsaviConnection connection, long value, string? tag = null)
    {
        using SatsaviCommand command = connection.CreateCommand();
        command.CommandText = "INSERT INTO t(id, v, tag) VALUES(@id, @v, @tag)";
        command.Parameters.AddWithValue("@id", value);
        command.Parameters.AddWithValue("@v", value);
        command.Parameters.AddWithValue("@tag", tag ?? value.ToString(System.Globalization.CultureInfo.InvariantCulture));
        command.ExecuteNonQuery();
    }

    private static void AssertRowsRoundTrip(SatsaviConnection connection, long[] values)
    {
        long[] sorted = values.OrderBy(value => value).ToArray();

        List<string[]> rows = DbHelper.Query(connection, "SELECT id, v FROM t ORDER BY id");
        Assert.Equal(sorted.Length, rows.Count);
        for (int i = 0; i < sorted.Length; i++)
        {
            string expected = sorted[i].ToString(System.Globalization.CultureInfo.InvariantCulture);
            Assert.Equal(expected, rows[i][0]);
            Assert.Equal(expected, rows[i][1]);
        }

        Assert.Equal(sorted.Select(Format).ToList(), IdsByIndexedRange(connection));

        foreach (long value in values)
        {
            Assert.Equal(Format(value), LookupById(connection, value));
            Assert.Equal(Format(value), LookupByIndexedValue(connection, value));
        }

        Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));
    }

    private static List<string> IdsByIndexedRange(SatsaviConnection connection)
    {
        List<string> ids = new();
        using SatsaviCommand command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM t WHERE v >= @min ORDER BY v";
        command.Parameters.AddWithValue("@min", long.MinValue);
        using SatsaviDataReader reader = command.ExecuteReader();
        while (reader.Read())
        {
            ids.Add(Format(reader.GetInt64(0)));
        }

        return ids;
    }

    private static string? LookupById(SatsaviConnection connection, long value)
    {
        using SatsaviCommand command = connection.CreateCommand();
        command.CommandText = "SELECT v FROM t WHERE id = @id";
        command.Parameters.AddWithValue("@id", value);
        using SatsaviDataReader reader = command.ExecuteReader();
        return reader.Read() ? Format(reader.GetInt64(0)) : null;
    }

    private static string? LookupByIndexedValue(SatsaviConnection connection, long value)
    {
        using SatsaviCommand command = connection.CreateCommand();
        command.CommandText = "SELECT id FROM t WHERE v = @v";
        command.Parameters.AddWithValue("@v", value);
        using SatsaviDataReader reader = command.ExecuteReader();
        return reader.Read() ? Format(reader.GetInt64(0)) : null;
    }

    private static string Format(long value)
        => value.ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static int ExpectedSqliteVarIntLength(ulong value)
    {
        int length = 1;
        while (length < 9 && value > (1UL << (7 * length)) - 1)
        {
            length++;
        }

        return length;
    }

    private static IEnumerable<long> BoundaryValues()
    {
        SortedSet<long> values = new() { 0, 1, -1, long.MaxValue, long.MinValue, long.MinValue + 1 };
        for (int bits = 7; bits <= 63; bits += 7)
        {
            long boundary = bits == 63 ? long.MinValue : 1L << bits;
            values.Add(unchecked(boundary - 1));
            values.Add(boundary);
            values.Add(unchecked(boundary + 1));
            values.Add(unchecked(-(boundary - 1)));
            values.Add(unchecked(-boundary));
            values.Add(unchecked(-(boundary + 1)));
        }

        for (int bits = 1; bits < 63; bits++)
        {
            values.Add(1L << bits);
            values.Add(-(1L << bits));
        }

        return values;
    }
}
