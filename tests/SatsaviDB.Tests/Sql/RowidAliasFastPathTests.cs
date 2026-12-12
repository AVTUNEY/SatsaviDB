using System.Collections.Generic;
using System.IO;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class RowidAliasFastPathTests
{
    [Theory]
    [InlineData("SELECT max(id) FROM t")]
    [InlineData("SELECT min(id) FROM t")]
    [InlineData("SELECT total(id) FROM t")]
    [InlineData("SELECT sum(id) FROM t")]
    [InlineData("SELECT avg(id) FROM t")]
    [InlineData("SELECT count(id) FROM t")]
    [InlineData("SELECT max(id), min(id) FROM t")]
    [InlineData("SELECT max(id) FROM t WHERE v > 'a'")]
    [InlineData("SELECT id, count(*) FROM t GROUP BY id ORDER BY id")]
    [InlineData("SELECT g, sum(id), max(id), min(id), total(id), count(id) FROM t GROUP BY g ORDER BY g")]
    [InlineData("SELECT g, sum(id) FROM t GROUP BY g")]
    [InlineData("SELECT id, v FROM t ORDER BY id")]
    [InlineData("SELECT id FROM t WHERE id > 1 ORDER BY id")]
    [InlineData("SELECT count(*) FROM t WHERE id = 1")]
    [InlineData("SELECT DISTINCT id FROM t ORDER BY id")]
    [InlineData("SELECT id + 0 FROM t ORDER BY 1")]
    [InlineData("SELECT count(*) FROM t WHERE id > 1")]
    [InlineData("SELECT count(*) FROM t WHERE id >= 2 AND id < 3")]
    [InlineData("SELECT id, sum(g) FROM t GROUP BY id")]
    public void IntegerPrimaryKeyReads_UseTheRowidOnLegacyRecords(string sql)
    {
        var (connection, directory) = DbHelper.OpenFileInTempDirectory();
        string path = Path.Combine(directory, "test.satsavi");
        try
        {
            DbHelper.Exec(connection, "CREATE TABLE t(id INTEGER, v, g)");
            DbHelper.Exec(connection, "INSERT INTO t VALUES(10, 'a', 1), (20, 'b', 1), (30, 'c', 2)");
            DbHelper.Exec(connection, "PRAGMA writable_schema = ON");
            DbHelper.Exec(connection,
                "UPDATE satsavi_master SET sql = 'CREATE TABLE t(id INTEGER PRIMARY KEY, v, g)' WHERE name = 't'");
            connection.Dispose();

            connection = DbHelper.OpenFile(path);
            string viaRowid = sql.Replace("id", "rowid").Replace("rowrowid", "rowid");
            List<string[]> expected = DbHelper.Query(connection, viaRowid);
            List<string[]> actual = DbHelper.Query(connection, sql);
            Assert.Equal(Flatten(expected), Flatten(actual));
        }
        finally
        {
            connection.Dispose();
            DbHelper.DeleteDirectoryRecursive(directory);
        }
    }

    private static string Flatten(List<string[]> rows)
    {
        var parts = new List<string>(rows.Count);
        foreach (string[] row in rows)
            parts.Add(string.Join("|", row));
        return string.Join(" / ", parts);
    }
}
