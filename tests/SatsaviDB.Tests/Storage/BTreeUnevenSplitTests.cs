using System.Globalization;
using System.Text;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class BTreeUnevenSplitTests
{
    [Theory]
    [InlineData(1900, 4000)]
    [InlineData(1300, 4050)]
    [InlineData(1900, 2500)]
    [InlineData(900, 3900)]
    public void LargeRowBetweenLargeRows_IsStored(int neighbours, int inserted)
    {
        using SatsaviConnection connection = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(connection, "CREATE TABLE t(id INTEGER PRIMARY KEY, c)");
        for (int id = 1; id <= 40; id++)
            DbHelper.Exec(connection, Invariant($"INSERT INTO t VALUES ({id * 10}, '{new string('n', neighbours)}')"));
        for (int id = 1; id < 40; id++)
            DbHelper.Exec(connection, Invariant($"INSERT INTO t VALUES ({id * 10 + 5}, '{new string('i', inserted)}')"));
        DbHelper.Exec(connection, Invariant($"UPDATE t SET c = '{new string('u', inserted)}' WHERE id % 20 = 0"));

        Assert.Equal(["79", Invariant($"{20L * neighbours + 59L * inserted}")], DbHelper.Query(connection, "SELECT count(*), sum(length(c)) FROM t").Single());
        Assert.Equal("ok", DbHelper.Query(connection, "PRAGMA integrity_check").Single()[0]);
    }

    [Theory]
    [InlineData(700, 5000)]
    [InlineData(950, 3000)]
    [InlineData(300, 8000)]
    public void ShortAndLongIndexKeys_ShareOneIndex(int keyLength, int rows)
    {
        using SatsaviConnection connection = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(connection, "CREATE TABLE t(id INTEGER PRIMARY KEY, c)");
        DbHelper.Exec(connection, "CREATE INDEX i ON t(c)");
        var insert = new StringBuilder("INSERT INTO t VALUES (1, NULL)");
        for (int id = 2; id <= rows; id++)
            insert.Append(CultureInfo.InvariantCulture, $", ({id}, NULL)");
        DbHelper.Exec(connection, insert.ToString());

        DbHelper.Exec(connection, Invariant($"UPDATE t SET c = '{new string('y', keyLength)}'"));
        Assert.Equal(Invariant($"{rows}"), DbHelper.Query(connection, "SELECT count(*) FROM t WHERE c > 'y'").Single()[0]);
        DbHelper.Exec(connection, Invariant($"UPDATE t SET c = id % 50 || '{new string('z', keyLength)}' WHERE id % 3 = 0"));
        DbHelper.Exec(connection, "UPDATE t SET c = id WHERE id % 3 = 1");
        Assert.Equal("ok", DbHelper.Query(connection, "PRAGMA integrity_check").Single()[0]);
    }

    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)]
    [InlineData(3, true)]
    [InlineData(4, true)]
    public void RowsOfEverySize_KeepTheirContent(int seed, bool indexed)
    {
        var random = new Random(seed);
        using SatsaviConnection connection = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(connection, "CREATE TABLE t(id INTEGER PRIMARY KEY, c)");
        if (indexed)
            DbHelper.Exec(connection, "CREATE INDEX i ON t(c)");
        int pagesBefore = PagesInUse(connection);
        var expected = new SortedDictionary<int, int>();
        for (int step = 0; step < 900; step++)
        {
            int id = random.Next(1, 400);
            int length = random.Next(4) switch { 0 => random.Next(40), 1 => random.Next(1800, 4200), 2 => random.Next(4200, 13000), _ => random.Next(900) };
            if (random.Next(8) == 0)
            {
                DbHelper.Exec(connection, Invariant($"DELETE FROM t WHERE id = {id}"));
                expected.Remove(id);
                continue;
            }
            DbHelper.Exec(connection, Invariant($"INSERT INTO t VALUES ({id}, '{new string((char)('a' + id % 26), length)}') ON CONFLICT(id) DO UPDATE SET c = excluded.c"));
            expected[id] = length;
        }

        var stored = DbHelper.Query(connection, "SELECT id, length(c), c = substr(c, 1, 1) || substr(c, 2), substr(c, 1, 1), length(replace(c, substr(c, 1, 1), '')) FROM t ORDER BY id");
        Assert.Equal(
            expected.Select(static row => Invariant($"{row.Key}|{row.Value}|{(row.Value == 0 ? "" : ((char)('a' + row.Key % 26)).ToString())}")),
            stored.Select(static row => $"{row[0]}|{row[1]}|{row[3]}"));
        Assert.All(stored, static row => Assert.True(row[1] == "0" || (row[2] == "1" && row[4] == "0")));
        Assert.Equal("ok", DbHelper.Query(connection, "PRAGMA integrity_check").Single()[0]);

        DbHelper.Exec(connection, "UPDATE t SET c = c || c || id");
        Assert.Equal(
            Invariant($"{expected.Sum(static row => 2L * row.Value + Invariant($"{row.Key}").Length)}"),
            DbHelper.Query(connection, "SELECT sum(length(c)) FROM t").Single()[0]);
        DbHelper.Exec(connection, "DELETE FROM t");
        Assert.Equal("ok", DbHelper.Query(connection, "PRAGMA integrity_check").Single()[0]);
        Assert.Equal(pagesBefore, PagesInUse(connection));
        DbHelper.Exec(connection, "DROP TABLE t");
        Assert.Equal(1, PagesInUse(connection));
    }

    [Theory]
    [InlineData(40)]
    [InlineData(1500)]
    [InlineData(9000)]
    public void DroppedTablesAndIndexes_ReturnTheirPages(int length)
    {
        using SatsaviConnection connection = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(connection, "CREATE TABLE kept(id INTEGER PRIMARY KEY, c)");
        DbHelper.Exec(connection, "INSERT INTO kept VALUES (1, 'kept')");
        int pagesBefore = PagesInUse(connection);
        for (int round = 0; round < 3; round++)
        {
            DbHelper.Exec(connection, "BEGIN");
            DbHelper.Exec(connection, "CREATE TABLE t(id INTEGER PRIMARY KEY, c, d UNIQUE)");
            for (int id = 1; id <= 300; id++)
                DbHelper.Exec(connection, Invariant($"INSERT INTO t VALUES ({id * 37 % 301}, '{id % 9}{new string('c', length)}{id}', {id})"));
            DbHelper.Exec(connection, "CREATE INDEX i ON t(c)");
            DbHelper.Exec(connection, "COMMIT");
            int withIndex = PagesInUse(connection);
            DbHelper.Exec(connection, "DROP INDEX i");
            Assert.True(PagesInUse(connection) < withIndex);
            DbHelper.Exec(connection, "BEGIN");
            DbHelper.Exec(connection, "DROP TABLE t");
            DbHelper.Exec(connection, "ROLLBACK");
            Assert.Equal("300", DbHelper.Scalar(connection, Invariant($"SELECT count(*) FROM t WHERE length(c) > {length}")));
            DbHelper.Exec(connection, "DROP TABLE t");
            Assert.Equal(pagesBefore, PagesInUse(connection));
            Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));
            Assert.Equal("kept", DbHelper.Scalar(connection, "SELECT c FROM kept"));
        }
    }

    [Fact]
    public void TablesBeingRead_AreNotDropped()
    {
        using SatsaviConnection connection = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(connection, "CREATE TABLE t(id INTEGER PRIMARY KEY, c)");
        DbHelper.Exec(connection, "INSERT INTO t VALUES (1, 'a'), (2, 'b'), (3, 'c')");
        using (SatsaviCommand command = connection.CreateCommand("SELECT c FROM t"))
        using (SatsaviDataReader reader = command.ExecuteReader())
        {
            Assert.True(reader.Read());
            Assert.ThrowsAny<Exception>(() => DbHelper.Exec(connection, "DROP TABLE t"));
            Assert.True(reader.Read());
            Assert.Equal("b", reader.GetString(0));
        }
        Assert.Equal("3", DbHelper.Scalar(connection, "SELECT count(*) FROM t"));
        DbHelper.Exec(connection, "DROP TABLE t");
        Assert.Equal(1, PagesInUse(connection));
    }

    private static int PagesInUse(SatsaviConnection connection)
        => int.Parse(DbHelper.Scalar(connection, "PRAGMA page_count")!, CultureInfo.InvariantCulture) -
           int.Parse(DbHelper.Scalar(connection, "PRAGMA freelist_count")!, CultureInfo.InvariantCulture);

    private static string Invariant(FormattableString text) => text.ToString(CultureInfo.InvariantCulture);
}
