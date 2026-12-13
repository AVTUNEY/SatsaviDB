using Xunit;

namespace SatsaviDB.Tests;

public sealed class ReturningCompletionTests
{
    [Theory]
    [InlineData("INSERT INTO t VALUES (4), (5), (6) RETURNING a", "1,2,3,4,5,6")]
    [InlineData("UPDATE t SET a = a + 10 RETURNING a", "11,12,13")]
    [InlineData("DELETE FROM t RETURNING a", "")]
    [InlineData("INSERT INTO t SELECT a + 5 FROM t RETURNING a", "1,2,3,6,7,8")]
    public void EveryRowIsChangedBeforeTheFirstRowIsReturned(string statement, string expected)
    {
        using var connection = DbHelper.OpenTemporaryFile();
        DbHelper.Exec(connection, "CREATE TABLE t(a)");
        DbHelper.Exec(connection, "INSERT INTO t VALUES (1), (2), (3)");
        using (var command = connection.CreateCommand())
        {
            command.CommandText = statement;
            using var reader = command.ExecuteReader();
            Assert.True(reader.Read());
        }

        Assert.Equal(expected, string.Join(',', DbHelper.Column(connection, "SELECT a FROM t ORDER BY a")));
        Assert.Equal("ok", DbHelper.Scalar(connection, "PRAGMA integrity_check"));
    }

    [Theory]
    [InlineData("INSERT INTO t VALUES (4) RETURNING a")]
    [InlineData("UPDATE t SET a = 9 WHERE a = 1 RETURNING a")]
    [InlineData("DELETE FROM t WHERE a = 1 RETURNING a")]
    public void ReadingOnlyTheFirstValue_StillRunsTriggersAndCommits(string statement)
    {
        string path = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}.satsavi");
        try
        {
            using var writer = DbHelper.OpenFile(path);
            DbHelper.Exec(writer, "CREATE TABLE t(a)");
            DbHelper.Exec(writer, "CREATE TABLE log(x)");
            DbHelper.Exec(writer, "CREATE TRIGGER i AFTER INSERT ON t BEGIN INSERT INTO log VALUES ('done'); END");
            DbHelper.Exec(writer, "CREATE TRIGGER u AFTER UPDATE ON t BEGIN INSERT INTO log VALUES ('done'); END");
            DbHelper.Exec(writer, "CREATE TRIGGER d AFTER DELETE ON t BEGIN INSERT INTO log VALUES ('done'); END");
            DbHelper.Exec(writer, "INSERT INTO t VALUES (1)");
            DbHelper.Exec(writer, "DELETE FROM log");
            using (var command = writer.CreateCommand())
            {
                command.CommandText = statement;
                Assert.NotNull(command.ExecuteScalar());
            }

            using var other = DbHelper.OpenFile(path);
            Assert.Equal("done", DbHelper.Scalar(other, "SELECT group_concat(x) FROM log"));
            DbHelper.Exec(other, "INSERT INTO log VALUES ('writable')");
        }
        finally
        {
            foreach (string file in Directory.GetFiles(Path.GetTempPath(), Path.GetFileName(path) + "*"))
                File.Delete(file);
        }
    }
}
