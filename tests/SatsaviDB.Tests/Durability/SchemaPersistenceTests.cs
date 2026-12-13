using System.Globalization;
using Microsoft.Data.Sqlite;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class SchemaPersistenceTests : IDisposable
{
    private const string CatalogQuery =
        "SELECT type, name, tbl_name, sql FROM {0} WHERE name NOT LIKE '%\\_content' ESCAPE '\\' ORDER BY type, name";

    private readonly string _tempDir;
    private readonly string _path;

    public SchemaPersistenceTests()
    {
        SQLitePCL.Batteries_V2.Init();
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _path = Path.Combine(_tempDir, "schema.satsavi");
    }

    public void Dispose() => DbHelper.DeleteDirectoryRecursive(_tempDir);

    [Fact]
    public void Trigger_SurvivesReopenAndFiresLikeSqlite()
    {
        string[] setup =
        {
            "CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT)",
            "CREATE TABLE log(x)",
            "CREATE TRIGGER tr AFTER INSERT ON t BEGIN INSERT INTO log VALUES (NEW.b || '!'); END",
            "INSERT INTO t VALUES (1, 'x')",
        };
        string[] afterReopen = { "INSERT INTO t VALUES (2, 'y')" };

        AssertSameAsSqliteAfterReopen(setup, afterReopen, "SELECT x FROM log ORDER BY x");
    }

    [Theory]
    [InlineData("c UNIQUE")]
    [InlineData("id INTEGER PRIMARY KEY, c UNIQUE")]
    [InlineData("a TEXT, c unique NOT NULL")]
    [InlineData("a TEXT, c INT UNIQUE")]
    [InlineData("a, c")]
    [InlineData("a INT NOT NULL, c TEXT NOT NULL")]
    [InlineData("a TEXT PRIMARY KEY, c TEXT")]
    [InlineData("c PRIMARY KEY")]
    [InlineData("a VARCHAR(10), c DEFAULT 'x'")]
    public void Table_KeepsItsTypesAndUniqueRulesAfterReopen(string columns)
    {
        string[] probes =
        {
            "PRAGMA table_xinfo(t)",
            "PRAGMA index_list(t)",
            "SELECT c, typeof(c) FROM t",
        };
        List<string[]>[] before;
        using (var connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, $"CREATE TABLE t({columns})");
            DbHelper.Exec(connection, columns.Contains("a ", StringComparison.Ordinal)
                ? "INSERT INTO t(a, c) VALUES ('1', '1')"
                : "INSERT INTO t(c) VALUES ('1')");
            before = probes.Select(probe => DbHelper.Query(connection, probe)).ToArray();
        }

        using var reopened = DbHelper.OpenFile(_path);
        for (int i = 0; i < probes.Length; i++)
            Assert.Equal(before[i], DbHelper.Query(reopened, probes[i]));
        bool rejectsDuplicates = before[1].Count > 0;
        var duplicate = Record.Exception(() => DbHelper.Exec(reopened, "INSERT INTO t SELECT * FROM t"));
        Assert.Equal(rejectsDuplicates || columns.Contains("PRIMARY KEY", StringComparison.Ordinal), duplicate != null);
    }

    [Fact]
    public void Trigger_IsVisibleToSecondConnectionAndDropPersists()
    {
        using (var first = OpenWal())
        using (var second = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(first, "CREATE TABLE t(a)");
            DbHelper.Exec(first, "CREATE TABLE log(x)");
            DbHelper.Exec(first, "CREATE TRIGGER tr AFTER INSERT ON t BEGIN INSERT INTO log VALUES (NEW.a); END");
            YieldWriter(first);
            DbHelper.Exec(second, "INSERT INTO t VALUES (7)");
            Assert.Equal("7", DbHelper.Scalar(first, "SELECT group_concat(x) FROM log"));
            DbHelper.Exec(second, "DROP TRIGGER tr");
            YieldWriter(second);
            DbHelper.Exec(first, "INSERT INTO t VALUES (8)");
            Assert.Equal("7", DbHelper.Scalar(first, "SELECT group_concat(x) FROM log"));
        }

        using var reopened = DbHelper.OpenFile(_path);
        DbHelper.Exec(reopened, "INSERT INTO t VALUES (9)");
        Assert.Equal("7", DbHelper.Scalar(reopened, "SELECT group_concat(x) FROM log"));
        Assert.Equal("0", DbHelper.Scalar(reopened, "SELECT count(*) FROM satsavi_master WHERE type = 'trigger'"));
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    [Fact]
    public void View_SurvivesReopenLikeSqlite()
    {
        string[] setup =
        {
            "CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT)",
            "INSERT INTO t VALUES (1, 'x'), (2, 'y'), (3, 'z')",
            "CREATE VIEW v AS SELECT a, b FROM t WHERE a > 1",
        };

        AssertSameAsSqliteAfterReopen(setup, Array.Empty<string>(), "SELECT a, b FROM v ORDER BY a");
        using var connection = DbHelper.OpenFile(_path);
        Assert.Equal("0", DbHelper.Scalar(connection, "SELECT rootpage FROM satsavi_master WHERE name = 'v'"));
    }

    [Fact]
    public void View_CreatedByAnotherConnection_IsVisible()
    {
        using var first = OpenWal();
        using var second = DbHelper.OpenFile(_path);
        DbHelper.Exec(first, "CREATE TABLE t(a)");
        DbHelper.Exec(first, "INSERT INTO t VALUES (1), (5)");
        DbHelper.Exec(first, "CREATE VIEW v AS SELECT a FROM t WHERE a > 2");
        YieldWriter(first);
        Assert.Equal("5", DbHelper.Scalar(second, "SELECT group_concat(a) FROM v"));
    }

    [Theory]
    [InlineData("ALTER TABLE t ADD COLUMN c INTEGER DEFAULT 5")]
    [InlineData("ALTER TABLE t ADD c TEXT NOT NULL DEFAULT 'n'")]
    [InlineData("ALTER TABLE t RENAME COLUMN b TO bb")]
    [InlineData("ALTER TABLE t RENAME TO t2")]
    [InlineData("ALTER TABLE t DROP COLUMN b")]
    public void AlterTable_PersistsCatalogTextAndRowsLikeSqlite(string alter)
    {
        string[] setup =
        {
            "CREATE TABLE t(a INTEGER PRIMARY KEY, b TEXT, d)",
            "INSERT INTO t VALUES (1, 'x', 10), (2, 'y', 20)",
            alter,
        };
        string table = alter.Contains("RENAME TO", StringComparison.Ordinal) ? "t2" : "t";

        AssertSameAsSqliteAfterReopen(setup, Array.Empty<string>(), $"SELECT * FROM {table} ORDER BY a");
        AssertCatalogMatchesSqlite(setup);
    }

    [Fact]
    public void AlterTable_RenamesRewriteDependentObjectsLikeSqlite()
    {
        string[] setup =
        {
            "CREATE TABLE p(id INTEGER PRIMARY KEY)",
            "CREATE TABLE ch(pid REFERENCES p(id), q)",
            "CREATE INDEX chq ON ch(q DESC, pid) WHERE q > 0",
            "CREATE TABLE log(x)",
            "CREATE TRIGGER tg AFTER UPDATE OF q ON ch WHEN NEW.q > 1 BEGIN DELETE FROM log WHERE x = OLD.q; INSERT INTO log VALUES (NEW.q); END",
            "CREATE VIEW vv AS SELECT k.q AS qq, pid FROM ch AS k JOIN p ON p.id = k.pid",
            "INSERT INTO p VALUES (1)",
            "INSERT INTO ch VALUES (1, 1)",
            "ALTER TABLE ch RENAME COLUMN q TO qn",
            "ALTER TABLE p RENAME COLUMN id TO pk",
            "ALTER TABLE ch RENAME TO child",
            "ALTER TABLE p RENAME TO parent",
        };
        string[] afterReopen = { "UPDATE child SET qn = 3" };

        AssertSameAsSqliteAfterReopen(setup, afterReopen, "SELECT x FROM log");
        AssertCatalogMatchesSqlite(setup);
        using var connection = DbHelper.OpenFile(_path);
        Assert.Equal(
            RunOnSqlite(setup.Concat(afterReopen).ToArray(), "SELECT qq, pid FROM vv"),
            DbHelper.Query(connection, "SELECT qq, pid FROM vv"));
    }

    [Fact]
    public void AlterTable_ConstraintExtensions_PersistAcrossReopen()
    {
        using (var connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, "CREATE TABLE p(id INTEGER, price REAL, name TEXT NOT NULL, note TEXT)");
            DbHelper.Exec(connection, "ALTER TABLE p ADD CONSTRAINT chk_price CHECK (price > 0)");
            DbHelper.Exec(connection, "ALTER TABLE p ADD CHECK (id >= 0)");
            DbHelper.Exec(connection, "ALTER TABLE p ALTER COLUMN name DROP NOT NULL");
            DbHelper.Exec(connection, "ALTER TABLE p ALTER COLUMN note SET NOT NULL");
        }

        using (var reopened = DbHelper.OpenFile(_path))
        {
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(reopened, "INSERT INTO p VALUES (1, -1, 'a', 'n')"));
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(reopened, "INSERT INTO p VALUES (-1, 1, 'a', 'n')"));
            Assert.Throws<SatsaviException>(() => DbHelper.Exec(reopened, "INSERT INTO p VALUES (1, 1, 'a', NULL)"));
            DbHelper.Exec(reopened, "INSERT INTO p VALUES (1, 1, NULL, 'n')");
            DbHelper.Exec(reopened, "ALTER TABLE p DROP CONSTRAINT chk_price");
        }

        using var final = DbHelper.OpenFile(_path);
        DbHelper.Exec(final, "INSERT INTO p VALUES (2, -5, NULL, 'n')");
        Assert.Equal("2", DbHelper.Scalar(final, "SELECT count(*) FROM p"));
        Assert.Equal("ok", DbHelper.Scalar(final, "PRAGMA integrity_check"));
    }

    [Fact]
    public void FtsTable_SurvivesReopenWithContent()
    {
        using (var connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, "CREATE VIRTUAL TABLE docs USING fts5(title, body)");
            DbHelper.Exec(connection, "INSERT INTO docs(title, body) VALUES ('hello', 'brave new world')");
            DbHelper.Exec(connection, "INSERT INTO docs(title, body) VALUES ('other', 'nothing here')");
            DbHelper.Exec(connection, "INSERT INTO docs(title, body) VALUES ('gone', 'world removed')");
            DbHelper.Exec(connection, "DELETE FROM docs WHERE title = 'gone'");
        }

        using var reopened = DbHelper.OpenFile(_path);
        Assert.Equal(
            new[] { new[] { "hello", "brave new world" } },
            DbHelper.Query(reopened, "SELECT title, body FROM docs WHERE docs MATCH 'world'"));
        Assert.Equal(
            new[] { new[] { "hello" }, new[] { "other" } },
            DbHelper.Query(reopened, "SELECT title FROM docs ORDER BY title"));
        DbHelper.Exec(reopened, "INSERT INTO docs(title, body) VALUES ('third', 'world again')");
        Assert.Equal(
            new[] { new[] { "hello" }, new[] { "third" } },
            DbHelper.Query(reopened, "SELECT title FROM docs WHERE docs MATCH 'world' ORDER BY title"));
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    [Fact]
    public void FtsTable_IsVisibleToSecondConnectionAndRollbackLeavesNoRows()
    {
        const string matchBeta = "SELECT body FROM docs WHERE docs MATCH 'beta' ORDER BY body";
        using var first = OpenWal();
        using var second = DbHelper.OpenFile(_path);
        DbHelper.Exec(first, "CREATE VIRTUAL TABLE docs USING fts5(body)");
        DbHelper.Exec(first, "INSERT INTO docs(body) VALUES ('alpha beta')");
        YieldWriter(first);
        Assert.Equal(new[] { new[] { "alpha beta" } }, DbHelper.Query(second, matchBeta));

        DbHelper.Exec(second, "INSERT INTO docs(body) VALUES ('beta gamma')");
        YieldWriter(second);
        Assert.Equal(new[] { new[] { "alpha beta" }, new[] { "beta gamma" } }, DbHelper.Query(first, matchBeta));

        DbHelper.Exec(first, "DROP TABLE docs");
        YieldWriter(first);
        Assert.Throws<SatsaviException>(() => DbHelper.Query(second, matchBeta));
        Assert.Equal("0", DbHelper.Scalar(second, "SELECT count(*) FROM satsavi_master"));
    }

    [Fact]
    public void FtsTable_RolledBackInsertLeavesNoRows()
    {
        using var connection = DbHelper.OpenFile(_path);
        DbHelper.Exec(connection, "CREATE VIRTUAL TABLE docs USING fts5(body)");
        DbHelper.Exec(connection, "INSERT INTO docs(body) VALUES ('alpha beta')");
        DbHelper.Exec(connection, "BEGIN");
        DbHelper.Exec(connection, "INSERT INTO docs(body) VALUES ('beta delta')");
        DbHelper.Exec(connection, "ROLLBACK");
        Assert.Equal(
            new[] { new[] { "alpha beta" } },
            DbHelper.Query(connection, "SELECT body FROM docs WHERE docs MATCH 'beta'"));
        Assert.Equal("1", DbHelper.Scalar(connection, "SELECT count(*) FROM docs_content"));
    }

    [Fact]
    public void SecondConnectionWrite_AfterRemoteDdl_UsesNewSchema()
    {
        using var first = OpenWal();
        using var second = DbHelper.OpenFile(_path);
        DbHelper.Exec(first, "CREATE TABLE u(a)");
        DbHelper.Exec(first, "INSERT INTO u VALUES (1)");
        YieldWriter(first);
        Assert.Equal("1", DbHelper.Scalar(second, "SELECT count(*) FROM u"));
        DbHelper.Exec(first, "CREATE UNIQUE INDEX ui ON u(a)");
        YieldWriter(first);
        Assert.Throws<SatsaviException>(() => DbHelper.Exec(second, "INSERT INTO u VALUES (1)"));
        Assert.Equal("1", DbHelper.Scalar(first, "SELECT count(*) FROM u"));
    }

    [Fact]
    public void UniqueColumnConstraint_IsEnforcedAfterReopen()
    {
        using (var connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, "CREATE TABLE u(a UNIQUE, b, c, UNIQUE(b, c))");
            DbHelper.Exec(connection, "INSERT INTO u VALUES (1, 1, 1)");
        }

        using var reopened = DbHelper.OpenFile(_path);
        var columnError = Assert.Throws<SatsaviException>(() => DbHelper.Exec(reopened, "INSERT INTO u VALUES (1, 2, 2)"));
        Assert.Contains("UNIQUE constraint failed", columnError.Message, StringComparison.Ordinal);
        var tableError = Assert.Throws<SatsaviException>(() => DbHelper.Exec(reopened, "INSERT INTO u VALUES (2, 1, 1)"));
        Assert.Contains("UNIQUE constraint failed", tableError.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void DropTable_RemovesItsIndexesAndTriggersFromCatalog()
    {
        using (var connection = DbHelper.OpenFile(_path))
        {
            DbHelper.Exec(connection, "CREATE TABLE d(a)");
            DbHelper.Exec(connection, "CREATE TABLE log(x)");
            DbHelper.Exec(connection, "CREATE INDEX di ON d(a)");
            DbHelper.Exec(connection, "CREATE TRIGGER dt AFTER INSERT ON d BEGIN INSERT INTO log VALUES (1); END");
            DbHelper.Exec(connection, "DROP TABLE d");
            DbHelper.Exec(connection, "CREATE TABLE d(b)");
            DbHelper.Exec(connection, "CREATE INDEX di ON d(b)");
        }

        using var reopened = DbHelper.OpenFile(_path);
        Assert.Equal(
            new[] { new[] { "index", "di", "CREATE INDEX di ON d(b)" } },
            DbHelper.Query(reopened, "SELECT type, name, sql FROM satsavi_master WHERE tbl_name = 'd' AND type <> 'table'"));
        Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
    }

    private SatsaviConnection OpenWal()
    {
        var connection = DbHelper.OpenFile(_path);
        DbHelper.Exec(connection, "PRAGMA journal_mode=WAL");
        return connection;
    }

    private static void YieldWriter(SatsaviConnection connection) => DbHelper.Scalar(connection, "SELECT 1");

    private void AssertSameAsSqliteAfterReopen(string[] setup, string[] afterReopen, string query)
    {
        using (var connection = DbHelper.OpenFile(_path))
        {
            foreach (string sql in setup)
                DbHelper.Exec(connection, sql);
        }

        List<string[]> actual;
        using (var reopened = DbHelper.OpenFile(_path))
        {
            foreach (string sql in afterReopen)
                DbHelper.Exec(reopened, sql);
            actual = DbHelper.Query(reopened, query);
            Assert.Equal("ok", DbHelper.Scalar(reopened, "PRAGMA integrity_check"));
        }

        Assert.Equal(RunOnSqlite(setup.Concat(afterReopen).ToArray(), query), actual);
    }

    private void AssertCatalogMatchesSqlite(string[] setup)
    {
        if (!File.Exists(_path))
        {
            using var connection = DbHelper.OpenFile(_path);
            foreach (string sql in setup)
                DbHelper.Exec(connection, sql);
        }

        using var reopened = DbHelper.OpenFile(_path);
        Assert.Equal(
            RunOnSqlite(setup, string.Format(CultureInfo.InvariantCulture, CatalogQuery, "sqlite_master")),
            DbHelper.Query(reopened, string.Format(CultureInfo.InvariantCulture, CatalogQuery, "satsavi_master")));
    }

    private static List<string[]> RunOnSqlite(string[] script, string query)
    {
        using var sqlite = new SqliteConnection("Data Source=:memory:");
        sqlite.Open();
        foreach (string sql in script)
        {
            using var command = sqlite.CreateCommand();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        var rows = new List<string[]>();
        using var select = sqlite.CreateCommand();
        select.CommandText = query;
        using var reader = select.ExecuteReader();
        while (reader.Read())
        {
            var row = new string[reader.FieldCount];
            for (int i = 0; i < row.Length; i++)
            {
                row[i] = reader.IsDBNull(i)
                    ? "null"
                    : Convert.ToString(reader.GetValue(i), CultureInfo.InvariantCulture) ?? "null";
            }

            rows.Add(row);
        }

        return rows;
    }
}
