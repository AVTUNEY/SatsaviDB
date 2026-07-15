using SatsaviDB;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class MemoryDatabaseStorageTests
{
    private static SatsaviConnection Open()
    {
        var connection = new SatsaviConnection(":memory:");
        connection.Open();
        return connection;
    }

    [Fact]
    public void SeparateDdlStatements_PreservePreviouslyAllocatedPages()
    {
        using var connection = Open();

        DbHelper.Exec(connection, "CREATE TABLE first_table(id INTEGER PRIMARY KEY, value TEXT)");
        DbHelper.Exec(connection, "INSERT INTO first_table VALUES (1, 'kept')");
        DbHelper.Exec(connection, "CREATE TABLE second_table(id INTEGER PRIMARY KEY, value TEXT)");
        DbHelper.Exec(connection, "CREATE INDEX second_value_idx ON second_table(value)");

        Assert.Equal("kept", DbHelper.Scalar(connection, "SELECT value FROM first_table WHERE id = 1"));
    }

    [Fact]
    public void InsertAndIndexGrowth_AcrossManyPages_RemainsQueryable()
    {
        using var connection = Open();
        DbHelper.Exec(connection, "CREATE TABLE items(id INTEGER PRIMARY KEY, bucket INTEGER, payload TEXT)");
        DbHelper.Exec(connection, "CREATE INDEX items_bucket_idx ON items(bucket)");
        DbHelper.Exec(connection, "BEGIN");

        using (var command = connection.CreateCommand())
        {
            command.CommandText = "INSERT INTO items VALUES (?1, ?2, ?3)";
            command.Prepare();
            for (var i = 1; i <= 5_000; i++)
            {
                command.Parameters.Clear();
                command.Parameters.AddWithValue("?1", i);
                command.Parameters.AddWithValue("?2", i % 17);
                command.Parameters.AddWithValue("?3", $"payload-{i:D5}-{new string('x', 40)}");
                command.ExecuteNonQuery();
            }
        }

        DbHelper.Exec(connection, "COMMIT");

        Assert.Equal("5000", DbHelper.Scalar(connection, "SELECT COUNT(*) FROM items"));
        Assert.Equal("payload-04096-xxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxxx",
            DbHelper.Scalar(connection, "SELECT payload FROM items WHERE id = 4096"));
        Assert.Equal("294", DbHelper.Scalar(connection, "SELECT COUNT(*) FROM items WHERE bucket = 3"));
        Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));
    }

    [Fact]
    public void Rollback_RestoresPagesAndDatabaseSize()
    {
        using var connection = Open();
        DbHelper.Exec(connection, "CREATE TABLE items(id INTEGER PRIMARY KEY, payload TEXT)");
        DbHelper.Exec(connection, "INSERT INTO items VALUES (1, 'before')");

        DbHelper.Exec(connection, "BEGIN");
        for (var i = 2; i <= 1_000; i++)
            DbHelper.Exec(connection, $"INSERT INTO items VALUES ({i}, 'temporary-{i}')");
        DbHelper.Exec(connection, "ROLLBACK");

        Assert.Equal("1", DbHelper.Scalar(connection, "SELECT COUNT(*) FROM items"));
        Assert.Equal("before", DbHelper.Scalar(connection, "SELECT payload FROM items WHERE id = 1"));
        Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));
    }

    [Fact]
    public void SavepointRollback_RestoresMemoryPages()
    {
        using var connection = Open();
        DbHelper.Exec(connection, "CREATE TABLE items(id INTEGER PRIMARY KEY, payload TEXT)");
        DbHelper.Exec(connection, "BEGIN");
        DbHelper.Exec(connection, "INSERT INTO items VALUES (1, 'outer')");
        DbHelper.Exec(connection, "SAVEPOINT page_growth");
        for (var i = 2; i <= 750; i++)
            DbHelper.Exec(connection, $"INSERT INTO items VALUES ({i}, 'discard-{i}-{new string('z', 30)}')");
        DbHelper.Exec(connection, "ROLLBACK TO page_growth");
        DbHelper.Exec(connection, "RELEASE page_growth");
        DbHelper.Exec(connection, "COMMIT");

        Assert.Equal("1", DbHelper.Scalar(connection, "SELECT COUNT(*) FROM items"));
        Assert.Equal("outer", DbHelper.Scalar(connection, "SELECT payload FROM items WHERE id = 1"));
        Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DeterministicMutationStress_MatchesModel(bool inMemory)
    {
        using var connection = inMemory ? Open() : DbHelper.OpenTemporaryFile();
        var expected = new SortedDictionary<int, string>();
        var random = new Random(0x5A75A71);

        DbHelper.Exec(connection, "CREATE TABLE items(id INTEGER PRIMARY KEY, payload TEXT)");
        DbHelper.Exec(connection, "CREATE INDEX items_payload_idx ON items(payload)");

        for (var batch = 0; batch < 15; batch++)
        {
            DbHelper.Exec(connection, "BEGIN");
            for (var operation = 0; operation < 200; operation++)
            {
                var id = random.Next(1, 1_200);
                var choice = random.Next(100);
                if (choice < 55)
                {
                    var payload = $"v-{batch:D2}-{operation:D3}-{new string((char)('a' + id % 26), id % 70)}";
                    DbHelper.Exec(connection,
                        $"INSERT INTO items(id, payload) VALUES ({id}, '{payload}') " +
                        "ON CONFLICT(id) DO UPDATE SET payload = excluded.payload");
                    expected[id] = payload;
                }
                else if (choice < 80)
                {
                    DbHelper.Exec(connection, $"DELETE FROM items WHERE id = {id}");
                    expected.Remove(id);
                }
                else if (expected.ContainsKey(id))
                {
                    var payload = $"updated-{batch}-{operation}";
                    DbHelper.Exec(connection, $"UPDATE items SET payload = '{payload}' WHERE id = {id}");
                    expected[id] = payload;
                }
            }
            DbHelper.Exec(connection, "COMMIT");
        }

        var actual = DbHelper.Query(connection, "SELECT id, payload FROM items ORDER BY id");
        Assert.Equal(expected.Count, actual.Count);
        Assert.Equal(expected.Select(pair => new[] { pair.Key.ToString(), pair.Value }), actual);
        Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));
    }
}
