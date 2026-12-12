using System;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class CollationComparisonDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialPair _db = new();

    public CollationComparisonDifferentialTests()
    {
        _db.Exec(
            "CREATE TABLE c(id INTEGER PRIMARY KEY, name TEXT COLLATE NOCASE, r TEXT COLLATE RTRIM, b TEXT, n INTEGER COLLATE NOCASE)",
            "INSERT INTO c VALUES (1, 'Abc', 'x ', 'Abc', 9), (2, 'abc', 'x', 'abc', 10), (3, 'ABD', 'y  ', 'ABD', 11), (4, NULL, NULL, NULL, NULL), (5, 'abd', 'y', 'abd', 12)",
            "CREATE TABLE d(id INTEGER PRIMARY KEY, b TEXT, r TEXT)",
            "INSERT INTO d VALUES (1, 'ABC', 'x'), (2, 'abd', 'y '), (3, 'zz', 'x')");
    }

    public void Dispose() => _db.Dispose();

    [Theory]
    [InlineData("SELECT id FROM c WHERE name = 'ABC' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE name > 'abc' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE name BETWEEN 'abc' AND 'abd' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE name IN ('abc') ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE name IN ('abc', 'ABD') ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE name IN ('ABC', 'x', 'y', 'z', 'q') ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE name NOT IN ('abc') ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE name NOT IN ('abc', 'zz', 'yy', 'ww') ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE r IN ('x', 'zz') ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE r = 'x' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE r = 'y ' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE r > 'x' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE r BETWEEN 'x' AND 'x' ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE b = 'ABC' COLLATE NOCASE ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE b COLLATE NOCASE IN ('ABC', 'abd') ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE name = 'ABC' COLLATE BINARY ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE b = name ORDER BY id")]
    [InlineData("SELECT id FROM c WHERE name = b ORDER BY id")]
    [InlineData("SELECT id, name < 'abd', name = 'ABC', r = 'x', name || '' = 'abc', name IS 'ABC', name IS NOT 'ABC' FROM c ORDER BY id")]
    [InlineData("SELECT id, n < 10, n + 1, n = 9 FROM c ORDER BY id")]
    [InlineData("SELECT CASE name WHEN 'ABC' THEN 1 ELSE 0 END FROM c ORDER BY id")]
    [InlineData("SELECT 'abc ' = 'abc' COLLATE RTRIM, 'ABC' = 'abc' COLLATE NOCASE, 'a' IN ('A' COLLATE NOCASE), 'a' IN ('A' COLLATE NOCASE, 'b')")]
    [InlineData("SELECT id, b IN ('ABC' COLLATE NOCASE), b IN ('ABC' COLLATE NOCASE, 'x'), name IN ('ABC' COLLATE BINARY, 'x') FROM c ORDER BY id")]
    [InlineData("SELECT c.id, d.id FROM c JOIN d ON c.name = d.b ORDER BY 1, 2")]
    [InlineData("SELECT c.id, d.id FROM c JOIN d ON d.b = c.name ORDER BY 1, 2")]
    [InlineData("SELECT c.id, d.id FROM d JOIN c ON c.r = d.r ORDER BY 1, 2")]
    [InlineData("SELECT c.id, d.id FROM c LEFT JOIN d ON c.name = d.b ORDER BY 1, 2")]
    public void ComparisonsUseSqliteCollation_WithAndWithoutIndexes(string sql)
    {
        _db.AssertSameRows(sql);
        _db.Exec("CREATE INDEX c_name ON c(name)", "CREATE INDEX c_r ON c(r)", "CREATE INDEX c_b ON c(b)",
            "CREATE INDEX d_b ON d(b)", "CREATE INDEX d_r ON d(r)", "ANALYZE");
        _db.AssertSameRows(sql);
    }
}
