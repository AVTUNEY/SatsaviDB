using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using Microsoft.Data.Sqlite;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class IdentifierCaseDifferentialTests
{
    private static readonly string[] Schema =
    [
        "CREATE TABLE Tab(Id INTEGER PRIMARY KEY, Name TEXT NOT NULL, \"MiXed\" INT)",
        "CREATE TABLE Other(ID INT, NAME TEXT)",
        "CREATE TABLE NoPk(Val INT)",
        "INSERT INTO tab VALUES (1, 'x', 2)",
        "INSERT INTO OTHER VALUES (1, 'o')",
        "INSERT INTO nopk VALUES (7)",
        "CREATE VIEW View1 AS SELECT ID, Name AS Nm, id+1 FROM tab",
        "CREATE INDEX IxName ON Tab(NAME DESC, Id)",
    ];

    [Theory]
    [InlineData("SELECT 1 AS Qz, 2 AS \"Quoted Name\", 3 AS [Brack], 4 AS `Back`, 5 Bare")]
    [InlineData("SELECT ID, name, MIXED, tab.NAME, TAB.id FROM TAB")]
    [InlineData("SELECT id AS ID, Id ident FROM tab")]
    [InlineData("SELECT COUNT(*), Max(Id), Upper(Name), Name || 'Z', abs( Id ) FROM Tab")]
    [InlineData("SELECT * FROM TAB")]
    [InlineData("SELECT Tab.*, T2.* FROM Tab JOIN Tab AS T2 USING (Id)")]
    [InlineData("SELECT * FROM Tab NATURAL JOIN Tab")]
    [InlineData("SELECT * FROM Tab JOIN Other ON tab.id = other.id")]
    [InlineData("SELECT * FROM Tab JOIN Other USING (id)")]
    [InlineData("SELECT * FROM Tab LEFT JOIN Other USING (ID)")]
    [InlineData("SELECT x.Id FROM Tab AS X")]
    [InlineData("SELECT Id FROM tab UNION SELECT ID FROM other")]
    [InlineData("SELECT Id AS Aa FROM tab UNION SELECT ID AS Bb FROM other")]
    [InlineData("SELECT * FROM VIEW1")]
    [InlineData("SELECT nm, NM, ID FROM view1")]
    [InlineData("WITH RECURSIVE Cnt(X) AS (SELECT 1 UNION ALL SELECT x+1 FROM cnt WHERE X<3) SELECT * FROM CNT")]
    [InlineData("WITH c AS (SELECT Id, NAME FROM tab) SELECT * FROM C")]
    [InlineData("WITH Cte(Aa, Bb) AS (SELECT 1, 2) SELECT aa, BB FROM cte")]
    [InlineData("WITH x(A) AS (SELECT 1) SELECT x.a FROM X")]
    [InlineData("SELECT * FROM (SELECT ID, NAME FROM tab)")]
    [InlineData("SELECT Sub.*, sub.XY FROM (SELECT ID AS Xy FROM tab) Sub")]
    [InlineData("SELECT ROWID, RowId, _ROWID_, OID FROM tab")]
    [InlineData("SELECT ROWID, Oid, VAL FROM nopk")]
    [InlineData("SELECT \"Mixed\" FROM (SELECT 5 AS mixed)")]
    [InlineData("SELECT Key, VALUE FROM json_each('[1]')")]
    [InlineData("SELECT * FROM Tab WHERE Id = 1 AND Id = 1")]
    [InlineData("SELECT 1  +  2, 'a'   ||   'b'")]
    public void ResultNames_MatchSqliteExactly(string sql) => AssertSameTranscript(sql);

    [Theory]
    [InlineData("INSERT INTO Tab(ID, NAME) VALUES (5, 'f') RETURNING *, NAME, id AS Hh, name || 'Q', ROWID")]
    [InlineData("UPDATE tab SET Name = 'z' WHERE ID = 1 RETURNING NAME, ID, *")]
    [InlineData("DELETE FROM tab WHERE id = 1 RETURNING Name, OID")]
    [InlineData("INSERT INTO NOPK VALUES (8) RETURNING val, rowid")]
    public void ReturningNames_MatchSqliteExactly(string sql) => AssertSameTranscript(sql);

    [Theory]
    [InlineData("PRAGMA table_info(TAB)")]
    [InlineData("PRAGMA table_xinfo(tab)")]
    [InlineData("SELECT name FROM pragma_table_info('TAB')")]
    [InlineData("PRAGMA index_list(TAB)")]
    [InlineData("PRAGMA index_info(ixname)")]
    [InlineData("SELECT type, name, tbl_name, sql FROM {master} ORDER BY name")]
    public void PragmaAndCatalogOutput_MatchSqliteExactly(string sql) => AssertSameTranscript(sql);

    [Theory]
    [InlineData("CREATE TABLE TAB(x)")]
    [InlineData("CREATE VIEW VIEW1 AS SELECT 1")]
    [InlineData("CREATE INDEX ixNAME ON tab(id)")]
    [InlineData("DROP TABLE NoSuch")]
    [InlineData("DROP VIEW NoView")]
    [InlineData("DROP INDEX NoIdx")]
    [InlineData("DROP TRIGGER NoTrig")]
    [InlineData("SELECT * FROM NoTab")]
    [InlineData("SELECT NoCol FROM tab")]
    [InlineData("SELECT TAB.Bogus FROM tab")]
    [InlineData("SELECT ID FROM Tab, Other")]
    [InlineData("SELECT * FROM tab ORDER BY NoSuch")]
    [InlineData("SELECT count(*) FROM tab GROUP BY Nope")]
    [InlineData("SELECT name FROM tab WHERE EXISTS (SELECT Bad FROM other)")]
    [InlineData("INSERT INTO tab(Bogus) VALUES (1)")]
    [InlineData("UPDATE tab SET Bogus = 1")]
    [InlineData("CREATE INDEX ix_bad ON tab(NoSuch)")]
    [InlineData("ALTER TABLE tab RENAME COLUMN NoCol TO Y")]
    [InlineData("ALTER TABLE tab ADD COLUMN NAME TEXT")]
    [InlineData("ALTER TABLE NoTable ADD COLUMN q")]
    [InlineData("SELECT Nofunc(1)")]
    [InlineData("INSERT INTO tab VALUES (3, NULL, 1)")]
    [InlineData("INSERT INTO tab VALUES (1, 'd', 1)")]
    public void ErrorMessages_KeepTheSpellingSqliteReports(string sql) => AssertSameTranscript(sql);

    [Fact]
    public void NonAsciiLetters_CompareExactlyLikeSqlite()
    {
        AssertSameTranscript(
            "SELECT ä FROM (SELECT 1 AS Ä)",
            "SELECT Ä FROM (SELECT 1 AS Ä)",
            "CREATE TABLE Ü(Äa INT, äa INT)",
            "SELECT * FROM Ü",
            "SELECT ÄA, äA FROM ü",
            "SELECT * FROM ü",
            "CREATE TABLE ü(X INT)",
            "INSERT INTO ü VALUES (5)",
            "SELECT * FROM ü",
            "SELECT name FROM {master} WHERE name IN ('Ü', 'ü') ORDER BY name",
            "SELECT 1 FROM (SELECT 1 AS ǅ) WHERE ǆ = 1",
            "SELECT 1 FROM (SELECT 1 AS ſ) WHERE S = 1",
            "SELECT 1 FROM (SELECT 1 AS K) WHERE K = 1");
    }

    [Fact]
    public void PlanCache_DoesNotShareNamesBetweenSpellings()
    {
        using var connection = DbHelper.OpenTemporaryFile();
        Assert.Equal(["Qz"], Names(connection, "SELECT 1 AS Qz"));
        Assert.Equal(["qz"], Names(connection, "SELECT 1 AS qz"));
        Assert.Equal(["QZ"], Names(connection, "select 1 as QZ"));
        Assert.Equal(["1 + 2"], Names(connection, "SELECT 1 + 2"));
        Assert.Equal(["1  +  2"], Names(connection, "SELECT 1  +  2"));
        Assert.Equal(["Qz"], Names(connection, "SELECT 1 AS Qz"));
    }

    [Fact]
    public void CreatedNames_SurviveReopenAsWritten()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        try
        {
            string path = Path.Combine(tempDir, "test.satsavi");
            using var sqlite = new SqliteConnection("Data Source=:memory:");
            SQLitePCL.Batteries_V2.Init();
            sqlite.Open();
            string[] statements =
            [
                .. Schema,
                "CREATE TRIGGER TrigA AFTER INSERT ON Tab BEGIN SELECT 1; END",
                "CREATE TABLE Seq(K INTEGER PRIMARY KEY AUTOINCREMENT, V)",
                "INSERT INTO SEQ(V) VALUES ('a')",
            ];
            using (connection)
            {
                foreach (string sql in statements)
                {
                    DbHelper.Exec(connection, sql);
                    Exec(sqlite, sql);
                }
            }

            string[] checks =
            [
                "SELECT type, name, tbl_name FROM {master} WHERE name NOT LIKE '%_sequence' ORDER BY type, name",
                "SELECT name, seq FROM {sequence}",
                "SELECT * FROM tab",
                "PRAGMA table_info(other)",
                "PRAGMA index_info(IXNAME)",
            ];
            using var reopened = DbHelper.OpenFile(path);
            foreach (string sql in checks)
                Assert.Equal(Describe(sqlite, sql), Describe(reopened, sql));
            Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void LowerCasedCatalogRowsFromOlderBuilds_KeepWorking()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        try
        {
            string path = Path.Combine(tempDir, "test.satsavi");
            using (connection)
            {
                DbHelper.Exec(connection, "CREATE TABLE Tab(Id INTEGER PRIMARY KEY, Name TEXT)");
                DbHelper.Exec(connection, "CREATE INDEX IxName ON Tab(Name)");
                DbHelper.Exec(connection, "CREATE VIEW View1 AS SELECT Id, Name AS Nm FROM Tab");
                DbHelper.Exec(connection, "CREATE TABLE Log(Msg TEXT)");
                DbHelper.Exec(connection, "CREATE TRIGGER TrigA AFTER INSERT ON Tab BEGIN INSERT INTO Log VALUES (NEW.Name); END");
                DbHelper.Exec(connection, "CREATE TABLE Seq(K INTEGER PRIMARY KEY AUTOINCREMENT, V)");
                DbHelper.Exec(connection, "INSERT INTO Seq(V) VALUES ('a'), ('b'), ('c')");
                DbHelper.Exec(connection, "DELETE FROM Seq WHERE K > 1");
                DbHelper.Exec(connection, "PRAGMA writable_schema = ON");
                DbHelper.Exec(connection, "UPDATE satsavi_master SET name = lower(name), tbl_name = lower(tbl_name)");
                DbHelper.Exec(connection, "UPDATE satsavi_sequence SET name = lower(name)");
            }

            using (var reopened = DbHelper.OpenFile(path))
            {
                Assert.Equal(
                    ["index|ixname|tab", "table|log|log", "table|satsavi_sequence|satsavi_sequence", "table|seq|seq",
                     "table|tab|tab", "trigger|triga|tab", "view|view1|view1"],
                    Rows(reopened, "SELECT type, name, tbl_name FROM satsavi_master ORDER BY type, name"));
                Assert.Equal(["Id", "Name"], Names(reopened, "SELECT * FROM TAB"));
                Assert.Equal(["Id", "Nm"], Names(reopened, "SELECT * FROM view1"));
                DbHelper.Exec(reopened, "INSERT INTO TAB VALUES (1, 'x')");
                Assert.Equal(["x"], Rows(reopened, "SELECT Msg FROM log"));
                DbHelper.Exec(reopened, "INSERT INTO SEQ(V) VALUES ('d')");
                Assert.Equal(["1|a", "4|d"], Rows(reopened, "SELECT K, V FROM seq ORDER BY K"));
                Assert.Equal(["seq|4"], Rows(reopened, "SELECT name, seq FROM satsavi_sequence"));
                var error = Assert.Throws<SatsaviException>(() => DbHelper.Exec(reopened, "CREATE TABLE TAB(x)"));
                Assert.Equal("table TAB already exists", error.Message);
                DbHelper.Exec(reopened, "DROP TRIGGER TRIGA");
                DbHelper.Exec(reopened, "DROP INDEX IXNAME");
                DbHelper.Exec(reopened, "DROP VIEW VIEW1");
                DbHelper.Exec(reopened, "ALTER TABLE SEQ RENAME TO SeqTwo");
                Assert.Equal(["SeqTwo|4"], Rows(reopened, "SELECT name, seq FROM satsavi_sequence"));
                Assert.Equal(
                    ["table|SeqTwo|SeqTwo", "table|log|log", "table|satsavi_sequence|satsavi_sequence", "table|tab|tab"],
                    Rows(reopened, "SELECT type, name, tbl_name FROM satsavi_master ORDER BY type, name"));
                Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
            }

            using (var again = DbHelper.OpenFile(path))
            {
                DbHelper.Exec(again, "DROP TABLE TAB");
                Assert.Equal(
                    ["table|SeqTwo|SeqTwo", "table|log|log", "table|satsavi_sequence|satsavi_sequence"],
                    Rows(again, "SELECT type, name, tbl_name FROM satsavi_master ORDER BY type, name"));
                Assert.Equal("ok", DbHelper.Scalar(again, "PRAGMA integrity_check"));
            }
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void AutoincrementCounter_UsesLargestRowAcrossSpellingsLeftByOlderBuilds()
    {
        var (connection, tempDir) = DbHelper.OpenFileInTempDirectory();
        try
        {
            string path = Path.Combine(tempDir, "test.satsavi");
            using (connection)
            {
                DbHelper.Exec(connection, "CREATE TABLE Seq(K INTEGER PRIMARY KEY AUTOINCREMENT, V)");
                DbHelper.Exec(connection, "INSERT INTO Seq(V) VALUES ('a')");
                DbHelper.Exec(connection, "PRAGMA writable_schema = ON");
                DbHelper.Exec(connection, "UPDATE satsavi_master SET name = lower(name), tbl_name = lower(tbl_name) WHERE name = 'Seq'");
                DbHelper.Exec(connection, "UPDATE satsavi_sequence SET name = 'seq', seq = 5");
                DbHelper.Exec(connection, "INSERT INTO satsavi_sequence(name, seq) VALUES ('Seq', 2)");
            }

            using var reopened = DbHelper.OpenFile(path);
            DbHelper.Exec(reopened, "INSERT INTO Seq(V) VALUES ('b')");
            Assert.Equal(["1|a", "6|b"], Rows(reopened, "SELECT K, V FROM Seq ORDER BY K"));
            Assert.Equal(["Seq|2", "seq|6"], Rows(reopened, "SELECT name, seq FROM satsavi_sequence ORDER BY name"));
        }
        finally
        {
            DbHelper.DeleteDirectoryRecursive(tempDir);
        }
    }

    [Fact]
    public void ReaderGetOrdinal_PrefersExactNameThenIgnoresCase()
    {
        const string sql = "SELECT 1 AS a, 2 AS A, 3 AS Bc";
        using var sqlite = new SqliteConnection("Data Source=:memory:");
        SQLitePCL.Batteries_V2.Init();
        sqlite.Open();
        using var sqliteCommand = sqlite.CreateCommand();
        sqliteCommand.CommandText = sql;
        using var expected = sqliteCommand.ExecuteReader();

        using var connection = DbHelper.OpenTemporaryFile();
        using var command = connection.CreateCommand(sql);
        using var actual = command.ExecuteReader();

        foreach (string name in new[] { "a", "A", "Bc" })
            Assert.Equal(expected.GetOrdinal(name), actual.GetOrdinal(name));
        Assert.Equal(2, actual.GetOrdinal("BC"));
        Assert.Equal(2, actual.GetOrdinal("bc"));
        for (int i = 0; i < expected.FieldCount; i++)
            Assert.Equal(expected.GetName(i), actual.GetName(i));
        Assert.Throws<IndexOutOfRangeException>(() => actual.GetOrdinal("missing"));
    }

    private static void AssertSameTranscript(params string[] statements)
    {
        using var harness = new SqliteDifferentialHarness();
        harness.ExecBoth(Schema);
        var expected = new StringBuilder();
        var actual = new StringBuilder();
        foreach (string sql in statements)
        {
            expected.Append(sql).Append(" => ").AppendLine(Describe(harness.Sqlite, sql));
            actual.Append(sql).Append(" => ").AppendLine(Describe(harness.Satsavi, sql));
        }
        Assert.Equal(expected.ToString(), actual.ToString());
    }

    private static string Describe(SqliteConnection connection, string sql)
    {
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql.Replace("{master}", "sqlite_master").Replace("{sequence}", "sqlite_sequence");
            using var reader = command.ExecuteReader();
            var names = new string[reader.FieldCount];
            for (int i = 0; i < names.Length; i++)
                names[i] = reader.GetName(i);
            var parts = new List<string> { string.Join(",", names) };
            while (reader.Read())
                parts.Add(FormatRow(reader.FieldCount, reader.IsDBNull, reader.GetValue));
            return string.Join(" / ", parts);
        }
        catch (SqliteException exception)
        {
            string message = exception.Message;
            int start = message.IndexOf('\'');
            return "error: " + (start >= 0 ? message[(start + 1)..^2] : message);
        }
    }

    private static string Describe(SatsaviConnection connection, string sql)
    {
        try
        {
            using var command = connection.CreateCommand(
                sql.Replace("{master}", "satsavi_master").Replace("{sequence}", "satsavi_sequence"));
            using var reader = command.ExecuteReader();
            var names = new string[reader.FieldCount];
            for (int i = 0; i < names.Length; i++)
                names[i] = reader.GetName(i);
            var parts = new List<string> { string.Join(",", names) };
            while (reader.Read())
                parts.Add(FormatRow(reader.FieldCount, reader.IsDBNull, reader.GetValue));
            return string.Join(" / ", parts);
        }
        catch (SatsaviException exception)
        {
            return "error: " + exception.Message;
        }
    }

    private static string FormatRow(int count, Func<int, bool> isNull, Func<int, object?> value)
    {
        var cells = new string[count];
        for (int i = 0; i < count; i++)
            cells[i] = isNull(i) ? "null" : Convert.ToString(value(i), CultureInfo.InvariantCulture)!;
        return string.Join("|", cells);
    }

    private static void Exec(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    private static List<string> Names(SatsaviConnection connection, string sql)
    {
        using var command = connection.CreateCommand(sql);
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        for (int i = 0; i < reader.FieldCount; i++)
            names.Add(reader.GetName(i));
        return names;
    }

    private static List<string> Rows(SatsaviConnection connection, string sql)
    {
        var rows = new List<string>();
        foreach (string[] row in DbHelper.Query(connection, sql))
            rows.Add(string.Join("|", row));
        return rows;
    }
}
