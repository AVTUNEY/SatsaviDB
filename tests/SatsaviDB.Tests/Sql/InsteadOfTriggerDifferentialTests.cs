using Xunit;

namespace SatsaviDB.Tests;

public sealed class InsteadOfTriggerDifferentialTests
{
    private static readonly string[] s_setup =
    [
        "CREATE TABLE t(id INTEGER PRIMARY KEY, a, b)",
        "CREATE TABLE log(n INTEGER PRIMARY KEY, e)",
        "CREATE VIEW w AS SELECT id, a, b FROM t",
        "CREATE TRIGGER wi INSTEAD OF INSERT ON w BEGIN INSERT INTO t VALUES(new.id, new.a, new.b); INSERT INTO log(e) VALUES('i ' || quote(new.id) || quote(new.a) || quote(new.b)); END",
        "CREATE TRIGGER wu INSTEAD OF UPDATE ON w BEGIN INSERT INTO log(e) VALUES('u ' || quote(old.id) || quote(old.a) || quote(old.b) || '>' || quote(new.id) || quote(new.a) || quote(new.b)); UPDATE t SET a = new.a, b = new.b WHERE id = old.id; END",
        "CREATE TRIGGER wd INSTEAD OF DELETE ON w BEGIN INSERT INTO log(e) VALUES('d ' || old.id); DELETE FROM t WHERE id = old.id; END",
    ];

    private static void AssertSame(params string[] statements)
        => SqliteScriptDifferential.AssertSameTranscript([.. s_setup, .. statements,
            "SELECT * FROM t ORDER BY id", "SELECT e FROM log ORDER BY n", "PRAGMA integrity_check"]);

    [Fact]
    public void Insert_MapsColumnListsDefaultsAndSelects()
        => AssertSame(
            "INSERT INTO w VALUES(1, 'x', 'y'), (2, 'p', 'q')",
            "INSERT INTO w(b, id) VALUES('only b', 3)",
            "INSERT INTO w SELECT id + 10, a, b FROM t WHERE id < 3",
            "INSERT INTO w(b, id) SELECT 'sel', 30",
            "INSERT INTO w(nosuch) VALUES(1)",
            "INSERT INTO w VALUES(1)",
            "INSERT INTO w DEFAULT VALUES");

    [Fact]
    public void Update_ChangesOnlyTheAssignedColumns()
        => AssertSame(
            "UPDATE w SET b = 'none'",
            "INSERT INTO t VALUES(1, 'x', 'y'), (2, 'p', 'q'), (3, 'm', 'n')",
            "UPDATE w SET b = 'B1' WHERE id = 1",
            "UPDATE w SET b = a, a = b WHERE id = 2",
            "UPDATE w SET nosuch = 1",
            "UPDATE w SET a = a || '!' WHERE b > 'm'");

    [Fact]
    public void Delete_VisitsEveryMatchingRow()
        => AssertSame(
            "DELETE FROM w",
            "INSERT INTO t VALUES(1, 'x', 'y'), (2, 'p', 'q'), (3, 'm', 'n')",
            "DELETE FROM w WHERE a = 'p'",
            "DELETE FROM w");
}
