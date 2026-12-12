using Xunit;

namespace SatsaviDB.Tests;

public class NocaseCollationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public NocaseCollationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE nc (id INTEGER PRIMARY KEY, name TEXT COLLATE NOCASE)");
        DbHelper.Exec(_conn, "INSERT INTO nc VALUES (1, 'Hello')");
        DbHelper.Exec(_conn, "INSERT INTO nc VALUES (2, 'World')");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact] public void MatchLower() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT id FROM nc WHERE name = 'hello'"));
    [Fact] public void MatchUpper() => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT id FROM nc WHERE name = 'HELLO'"));
    [Fact] public void MatchMixed() => Assert.Equal("2", DbHelper.Scalar(_conn, "SELECT id FROM nc WHERE name = 'wOrLd'"));
    [Fact] public void NoMatch() => Assert.Equal("0", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM nc WHERE name = 'xyz'"));
}

public class GeneratedColumnTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public GeneratedColumnTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE gen (id INTEGER PRIMARY KEY, x INTEGER, y INTEGER GENERATED ALWAYS AS (x * 2) STORED)");
        DbHelper.Exec(_conn, "INSERT INTO gen(id, x) VALUES (1, 5)");
        DbHelper.Exec(_conn, "INSERT INTO gen(id, x) VALUES (2, 10)");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact] public void StoredRow1() => Assert.Equal("10", DbHelper.Scalar(_conn, "SELECT y FROM gen WHERE id = 1"));
    [Fact] public void StoredRow2() => Assert.Equal("20", DbHelper.Scalar(_conn, "SELECT y FROM gen WHERE id = 2"));
    [Fact] public void InExpr() => Assert.Equal("11", DbHelper.Scalar(_conn, "SELECT y + 1 FROM gen WHERE id = 1"));
}

public class CheckConstraintTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public CheckConstraintTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE chk (id INTEGER PRIMARY KEY, age INTEGER CHECK(age >= 0))");
        DbHelper.Exec(_conn, "INSERT INTO chk VALUES (1, 25)");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void ValidInsertPasses()
        => Assert.Equal("25", DbHelper.Scalar(_conn, "SELECT age FROM chk WHERE id = 1"));

    [Fact]
    public void ViolationThrows()
        => Assert.ThrowsAny<Exception>(() => DbHelper.Exec(_conn, "INSERT INTO chk VALUES (2, -5)"));
}

public class ForeignKeyTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public ForeignKeyTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "PRAGMA foreign_keys = ON");
        DbHelper.Exec(_conn, "CREATE TABLE parent (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE child  (id INTEGER PRIMARY KEY, parent_id INTEGER REFERENCES parent(id))");
        DbHelper.Exec(_conn, "INSERT INTO parent VALUES (1, 'Alice')");
        DbHelper.Exec(_conn, "INSERT INTO child  VALUES (1, 1)");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void ValidChildInserts()
        => Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT parent_id FROM child WHERE id = 1"));

    [Fact]
    public void InvalidChildThrows()
        => Assert.ThrowsAny<Exception>(() => DbHelper.Exec(_conn, "INSERT INTO child VALUES (2, 99)"));
}

public class IndexTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public IndexTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE idx (id INTEGER PRIMARY KEY, name TEXT, score INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO idx VALUES (1, 'Alice', 90)");
        DbHelper.Exec(_conn, "INSERT INTO idx VALUES (2, 'Bob',   75)");
        DbHelper.Exec(_conn, "INSERT INTO idx VALUES (3, 'Carol', 90)");
        DbHelper.Exec(_conn, "INSERT INTO idx VALUES (4, 'Dave',  60)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_score ON idx(score)");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void RowidLookup()
        => Assert.Equal("Bob", DbHelper.Scalar(_conn, "SELECT name FROM idx WHERE id = 2"));

    [Fact]
    public void IndexEqualityScan()
        => Assert.Equal("Alice", DbHelper.Scalar(_conn, "SELECT name FROM idx WHERE score = 90 LIMIT 1"));

    [Fact]
    public void FullScan()
        => Assert.Equal("4", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM idx"));

    [Fact]
    public void IndexAfterInsert()
    {
        DbHelper.Exec(_conn, "INSERT INTO idx VALUES (5, 'Eve', 90)");
        Assert.Equal("3", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM idx WHERE score = 90"));
    }

    [Fact]
    public void IndexAfterDelete()
    {
        DbHelper.Exec(_conn, "DELETE FROM idx WHERE id = 3");
        Assert.Equal("1", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM idx WHERE score = 90"));
    }

    [Fact]
    public void DropIndex()
    {
        DbHelper.Exec(_conn, "DROP INDEX idx_score");
        Assert.Equal("Alice", DbHelper.Scalar(_conn, "SELECT name FROM idx WHERE id = 1"));
    }

    [Fact]
    public void CreateIndexIfNotExists()
    {
        DbHelper.Exec(_conn, "CREATE INDEX IF NOT EXISTS idx_name ON idx(name)");
        Assert.Equal("75", DbHelper.Scalar(_conn, "SELECT score FROM idx WHERE name = 'Bob'"));
    }
}

public class UniqueConstraintTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public UniqueConstraintTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE u (id INTEGER PRIMARY KEY, email TEXT UNIQUE)");
        DbHelper.Exec(_conn, "INSERT INTO u VALUES (1, 'a@b.com')");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void DuplicateOnUniqueIndexThrows()
        => Assert.ThrowsAny<Exception>(() => DbHelper.Exec(_conn, "INSERT INTO u VALUES (2, 'a@b.com')"));

    [Fact]
    public void DistinctValueAllowed()
    {
        DbHelper.Exec(_conn, "INSERT INTO u VALUES (2, 'c@d.com')");
        Assert.Equal("2", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM u"));
    }

    [Fact]
    public void NullValuesNotUnique()
    {
        DbHelper.Exec(_conn, "INSERT INTO u VALUES (2, NULL)");
        DbHelper.Exec(_conn, "INSERT INTO u VALUES (3, NULL)");
        Assert.Equal("3", DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM u"));
    }

    [Fact]
    public void UpdateToExistingUniqueThrows()
    {
        DbHelper.Exec(_conn, "INSERT INTO u VALUES (2, 'c@d.com')");
        Assert.ThrowsAny<Exception>(() => DbHelper.Exec(_conn, "UPDATE u SET email='a@b.com' WHERE id=2"));
    }

    [Fact]
    public void UpdateToSameValueAllowed()
    {
        DbHelper.Exec(_conn, "UPDATE u SET email='a@b.com' WHERE id=1");
        Assert.Equal("a@b.com", DbHelper.Scalar(_conn, "SELECT email FROM u WHERE id=1"));
    }
}

public class NotNullConstraintTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public NotNullConstraintTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE nn (id INTEGER PRIMARY KEY, name TEXT NOT NULL, val INTEGER)");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void InsertNullIntoNotNullThrows()
        => Assert.ThrowsAny<Exception>(() => DbHelper.Exec(_conn, "INSERT INTO nn VALUES (1, NULL, 10)"));

    [Fact]
    public void InsertValueAllowed()
    {
        DbHelper.Exec(_conn, "INSERT INTO nn VALUES (1, 'Alice', 10)");
        Assert.Equal("Alice", DbHelper.Scalar(_conn, "SELECT name FROM nn WHERE id=1"));
    }

    [Fact]
    public void NullableColumnAcceptsNull()
    {
        DbHelper.Exec(_conn, "INSERT INTO nn VALUES (1, 'Alice', NULL)");
        Assert.Equal("", DbHelper.Scalar(_conn, "SELECT val FROM nn WHERE id=1") ?? "");
    }

    [Fact]
    public void UpdateToNullOnNotNullThrows()
    {
        DbHelper.Exec(_conn, "INSERT INTO nn VALUES (1, 'Alice', 10)");
        Assert.ThrowsAny<Exception>(() => DbHelper.Exec(_conn, "UPDATE nn SET name=NULL WHERE id=1"));
    }
}

public class IntersectExceptTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public IntersectExceptTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void IntersectReturnsCommon()
    {
        var rows = DbHelper.Column(_conn, "SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 INTERSECT SELECT 2 UNION ALL SELECT 3");
        Assert.Contains("2", rows);
        Assert.Contains("3", rows);
    }

    [Fact]
    public void IntersectWithNoOverlapReturnsEmpty()
    {
        var rows = DbHelper.Column(_conn, "SELECT 1 INTERSECT SELECT 2");
        Assert.Empty(rows);
    }

    [Fact]
    public void IntersectIdentical()
    {
        var rows = DbHelper.Column(_conn, "SELECT 42 INTERSECT SELECT 42");
        Assert.Single(rows);
        Assert.Equal("42", rows[0]);
    }

    [Fact]
    public void ExceptRemovesRows()
    {
        var rows = DbHelper.Column(_conn, "SELECT 1 UNION ALL SELECT 2 UNION ALL SELECT 3 EXCEPT SELECT 2");
        Assert.DoesNotContain("2", rows);
        Assert.Contains("1", rows);
        Assert.Contains("3", rows);
    }

    [Fact]
    public void ExceptAllRemoved()
    {
        var rows = DbHelper.Column(_conn, "SELECT 5 EXCEPT SELECT 5");
        Assert.Empty(rows);
    }

    [Fact]
    public void ExceptNothingToRemove()
    {
        var rows = DbHelper.Column(_conn, "SELECT 7 EXCEPT SELECT 99");
        Assert.Single(rows);
        Assert.Equal("7", rows[0]);
    }
}


public class DeferredForeignKeyTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public DeferredForeignKeyTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void DeferrableFK_ParsesWithoutError()
    {
        DbHelper.Exec(_conn, "CREATE TABLE parent (id INTEGER PRIMARY KEY)");
        DbHelper.Exec(_conn, @"CREATE TABLE child (
            id INTEGER PRIMARY KEY,
            pid INTEGER REFERENCES parent(id) DEFERRABLE INITIALLY DEFERRED
        )");

    }

    [Fact]
    public void DeferrableFK_ImmediateInsert_DoesNotThrow()
    {
        DbHelper.Exec(_conn, "PRAGMA foreign_keys = ON");
        DbHelper.Exec(_conn, "CREATE TABLE parent (id INTEGER PRIMARY KEY)");
        DbHelper.Exec(_conn, "INSERT INTO parent VALUES (1)");
        DbHelper.Exec(_conn, @"CREATE TABLE child (
            id INTEGER PRIMARY KEY,
            pid INTEGER REFERENCES parent(id) DEFERRABLE INITIALLY DEFERRED
        )");
        DbHelper.Exec(_conn, "INSERT INTO child VALUES (1, 1)");
        var cnt = DbHelper.Scalar(_conn, "SELECT COUNT(*) FROM child");
        Assert.Equal("1", cnt);
    }

    [Fact]
    public void DeferrableFK_ViolationAtCommit_Throws()
    {
        DbHelper.Exec(_conn, "PRAGMA foreign_keys = ON");
        DbHelper.Exec(_conn, "CREATE TABLE parent (id INTEGER PRIMARY KEY)");
        DbHelper.Exec(_conn, @"CREATE TABLE child (
            id INTEGER PRIMARY KEY,
            pid INTEGER REFERENCES parent(id) DEFERRABLE INITIALLY DEFERRED
        )");
        DbHelper.Exec(_conn, "BEGIN");
        DbHelper.Exec(_conn, "INSERT INTO child VALUES (1, 99)");
        var ex = Assert.ThrowsAny<Exception>(() => DbHelper.Exec(_conn, "COMMIT"));
        Assert.Contains("FOREIGN KEY", ex.Message, StringComparison.OrdinalIgnoreCase);
    }
}
