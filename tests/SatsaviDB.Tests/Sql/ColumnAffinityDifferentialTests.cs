using System.Collections.Generic;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ColumnAffinityDifferentialTests
{
    private static readonly string[] AffinityRows =
    {
        "INSERT INTO n VALUES (1.0, 1.0, 1, 1, 1)",
        "INSERT INTO n VALUES ('1e2', '1e2', '1e2', '1e2', '1e2')",
        "INSERT INTO n VALUES ('12abc', '12abc', '12abc', '12abc', '12abc')",
        "INSERT INTO n VALUES (' 12 ', '  12', '0x10', 12, ' 12 ')",
        "INSERT INTO n VALUES (x'3132', x'3132', x'3132', x'3132', x'3132')",
        "INSERT INTO n VALUES ('1.', '.5', '-0', 1.5, '1.')",
        "INSERT INTO n VALUES (9223372036854775807, '9223372036854775807', 9223372036854775807, 9223372036854775807, '9223372036854775808')",
        "INSERT INTO n VALUES ('1e400', '-1e400', 'inf', 1e20, '-1e400')",
        "INSERT INTO n VALUES (1e18, 9.2233720368547758e18, '+7', -0.0, '+7')",
        "INSERT INTO n VALUES (NULL, '1.0', '3.5', 123456789012345.0, 0.1)",
    };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InsertedValues_TakeTheColumnAffinity(bool withIndexes)
    {
        var statements = new List<string> { "CREATE TABLE n(d NUMERIC, i INTEGER, r REAL, t TEXT, b BLOB)" };
        if (withIndexes)
            statements.AddRange(IndexesOnEveryColumn());
        statements.AddRange(AffinityRows);
        statements.Add("SELECT d, typeof(d), i, typeof(i), r, typeof(r), t, typeof(t), b, typeof(b) FROM n ORDER BY rowid");
        statements.Add("SELECT rowid FROM n WHERE t = '1' ORDER BY rowid");
        statements.Add("SELECT rowid FROM n WHERE i = 100 ORDER BY rowid");
        statements.Add("SELECT rowid FROM n WHERE r = 7 ORDER BY rowid");
        statements.Add("SELECT rowid, t FROM n ORDER BY t, rowid");
        statements.Add("SELECT rowid, d FROM n ORDER BY d, rowid");
        statements.Add("PRAGMA integrity_check");
        SqliteScriptDifferential.AssertSameTranscript(statements.ToArray());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpdatedValues_TakeTheColumnAffinity(bool withIndexes)
    {
        var statements = new List<string> { "CREATE TABLE n(d NUMERIC, i INTEGER, r REAL, t TEXT, b BLOB)" };
        if (withIndexes)
            statements.AddRange(IndexesOnEveryColumn());
        statements.Add("INSERT INTO n VALUES (0, 0, 0, 0, 0), (0, 0, 0, 0, 0), (0, 0, 0, 0, 0)");
        statements.Add("UPDATE n SET d = '42' WHERE rowid = 1");
        statements.Add("UPDATE n SET t = 5 WHERE rowid = 1");
        statements.Add("UPDATE n SET i = '43', r = 4, t = 4.5 WHERE rowid = 2");
        statements.Add("UPDATE n SET i = i || '1', r = '2.50', b = 7 WHERE rowid = 3");
        statements.Add("SELECT d, typeof(d), i, typeof(i), r, typeof(r), t, typeof(t), b, typeof(b) FROM n ORDER BY rowid");
        statements.Add("SELECT rowid FROM n WHERE t = '5' OR t = '4.5' ORDER BY rowid");
        statements.Add("SELECT rowid FROM n WHERE i = 43 OR i = 1 ORDER BY rowid");
        statements.Add("PRAGMA integrity_check");
        SqliteScriptDifferential.AssertSameTranscript(statements.ToArray());
    }

    [Fact]
    public void InsertSelectUpsertAndCreateTableAsSelect_ApplyAffinity()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE src(x)",
            "INSERT INTO src VALUES (1), ('2'), (3.0), ('4.0'), ('x')",
            "CREATE TABLE dst(t TEXT, i INTEGER, r REAL)",
            "CREATE INDEX dst_t ON dst(t)",
            "INSERT INTO dst SELECT x, x, x FROM src",
            "SELECT t, typeof(t), i, typeof(i), r, typeof(r) FROM dst ORDER BY rowid",
            "SELECT rowid FROM dst WHERE t = '3.0'",
            "CREATE TABLE up(k INTEGER PRIMARY KEY, v TEXT, w REAL)",
            "INSERT INTO up VALUES (1, 'a', 0)",
            "INSERT INTO up VALUES (1, 'b', 0) ON CONFLICT(k) DO UPDATE SET v = 99, w = 2",
            "INSERT INTO up VALUES ('2', 3, '4')",
            "SELECT k, typeof(k), v, typeof(v), w, typeof(w) FROM up ORDER BY k",
            "CREATE TABLE typed(i INTEGER, t TEXT)",
            "INSERT INTO typed VALUES (1, 2)",
            "CREATE TABLE copy AS SELECT i, t FROM typed",
            "INSERT INTO copy VALUES ('7', 8)",
            "SELECT i, typeof(i), t, typeof(t) FROM copy ORDER BY rowid");
    }

    [Fact]
    public void ConstraintsAndTriggers_SeeConvertedValues()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE c(a TEXT CHECK(typeof(a) = 'text'), b INTEGER CHECK(typeof(b) <> 'text'))",
            "INSERT INTO c VALUES (1, '2')",
            "UPDATE c SET a = 3, b = '4'",
            "CREATE TABLE log(v, kind)",
            "CREATE TRIGGER c_ins BEFORE INSERT ON c BEGIN INSERT INTO log VALUES (NEW.a, typeof(NEW.a)); END",
            "INSERT INTO c VALUES (5, 6)",
            "SELECT a, typeof(a), b, typeof(b) FROM c ORDER BY rowid",
            "SELECT v, kind FROM log");
    }

    [Fact]
    public void StrictTables_ConvertLosslesslyBeforeTheTypeCheck()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE s(a INTEGER, b REAL, c TEXT, d BLOB, e ANY, f INT) STRICT",
            "INSERT INTO s VALUES ('12', 3, 'x', x'00', 1, 1.0)",
            "INSERT INTO s VALUES (1.0, '2.5', 5, x'00', '5', '7')",
            "INSERT INTO s(a) VALUES ('abc')",
            "INSERT INTO s(a) VALUES (1.5)",
            "INSERT INTO s(a) VALUES (1e19)",
            "INSERT INTO s(f) VALUES ('x')",
            "INSERT INTO s(d) VALUES (5)",
            "INSERT INTO s(d) VALUES ('t')",
            "INSERT INTO s(c) VALUES (x'00')",
            "UPDATE s SET c = 4.5 WHERE a = 12",
            "SELECT a, typeof(a), b, typeof(b), c, typeof(c), e, typeof(e), f, typeof(f) FROM s ORDER BY rowid");
    }

    [Fact]
    public void VirtualGeneratedColumns_TakeTheDeclaredAffinity()
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE g(a, b TEXT GENERATED ALWAYS AS (a + 1), c INTEGER GENERATED ALWAYS AS (a || '') STORED, d REAL GENERATED ALWAYS AS (a * 2))",
            "INSERT INTO g(a) VALUES (1), ('2')",
            "SELECT b, typeof(b), c, typeof(c), d, typeof(d) FROM g ORDER BY rowid",
            "SELECT a FROM g WHERE b = '2'");
    }

    private static IEnumerable<string> IndexesOnEveryColumn()
    {
        yield return "CREATE INDEX n_d ON n(d)";
        yield return "CREATE INDEX n_i ON n(i)";
        yield return "CREATE INDEX n_r ON n(r)";
        yield return "CREATE INDEX n_t ON n(t)";
        yield return "CREATE INDEX n_b ON n(b)";
    }
}
