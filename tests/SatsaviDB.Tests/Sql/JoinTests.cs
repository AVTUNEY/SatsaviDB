using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using SatsaviDB;
using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public class JoinTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public JoinTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE dept (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE emp  (id INTEGER PRIMARY KEY, name TEXT, dept_id INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO dept VALUES (1,'Engineering'),(2,'Sales'),(3,'HR')");
        DbHelper.Exec(_conn, "INSERT INTO emp  VALUES (1,'Alice',1),(2,'Bob',1),(3,'Carol',2)");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void InnerJoinOn()
        => Assert.Equal(["Alice", "Bob", "Carol"],
            DbHelper.ColumnTimeout(_conn, "SELECT e.name FROM emp e JOIN dept d ON e.dept_id = d.id ORDER BY e.id"));

    [Fact]
    public void LeftJoinAllDepts()
    {
        var rows = DbHelper.ColumnTimeout(_conn,
            "SELECT d.name FROM dept d LEFT JOIN emp e ON e.dept_id = d.id ORDER BY d.id, e.id");
        Assert.Contains("HR", rows);
        Assert.Contains("Engineering", rows);
        Assert.Contains("Sales", rows);
    }

    [Fact]
    public void LeftJoinNullExtension()
    {
        var rows = DbHelper.ColumnTimeout(_conn,
            "SELECT d.name, e.name FROM dept d LEFT JOIN emp e ON d.id = e.dept_id ORDER BY d.id, e.id",
            col: 1);
        Assert.Contains("Alice", rows);
        Assert.Contains("null", rows);
    }

    [Fact]
    public void LeftJoinOnIntegerPrimaryKey_UsesRowidProbeAndKeepsNullOuterKeys()
    {
        DbHelper.Exec(_conn, "CREATE TABLE outer_nullable (id INTEGER PRIMARY KEY, category INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE lookup_pk (category INTEGER PRIMARY KEY, label TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO outer_nullable VALUES (1, 1), (2, NULL), (3, 9)");
        DbHelper.Exec(_conn, "INSERT INTO lookup_pk VALUES (1, 'one')");

        var rows = DbHelper.Query(_conn, """
            SELECT o.id, l.label
            FROM outer_nullable o
            LEFT JOIN lookup_pk l ON l.category = o.category
            ORDER BY o.id
        """);

        Assert.Equal(3, rows.Count);
        Assert.Equal(["1", "one"], rows[0]);
        Assert.Equal(["2", "null"], rows[1]);
        Assert.Equal(["3", "null"], rows[2]);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT o.id, l.label
            FROM outer_nullable o
            LEFT JOIN lookup_pk l ON l.category = o.category
            ORDER BY o.id
        """, col: 1);

        Assert.Contains("NotExists", opcodes);
        Assert.Contains("NullRow", opcodes);
        Assert.DoesNotContain("SorterOpen", opcodes);
    }

    [Fact]
    public void LeftJoinOuterRowidRange_SeeksOuterTable()
    {
        DbHelper.Exec(_conn, "CREATE TABLE left_range_outer (id INTEGER PRIMARY KEY, category INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE left_range_lookup (category INTEGER PRIMARY KEY, label TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO left_range_outer VALUES (1, 1), (2, 2), (3, NULL), (4, 9), (5, 1)");
        DbHelper.Exec(_conn, "INSERT INTO left_range_lookup VALUES (1, 'one'), (2, 'two')");

        var rows = DbHelper.Query(_conn, """
            SELECT o.id, l.label
            FROM left_range_outer o
            LEFT JOIN left_range_lookup l ON l.category = o.category
            WHERE o.id >= 2 AND o.id < 5
            ORDER BY o.id
        """);

        Assert.Equal(3, rows.Count);
        Assert.Equal(["2", "two"], rows[0]);
        Assert.Equal(["3", "null"], rows[1]);
        Assert.Equal(["4", "null"], rows[2]);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT o.id, l.label
            FROM left_range_outer o
            LEFT JOIN left_range_lookup l ON l.category = o.category
            WHERE o.id >= 2 AND o.id < 5
            ORDER BY o.id
        """, col: 1);

        Assert.Contains("SeekGE", opcodes);
        Assert.Contains("NullRow", opcodes);
        Assert.DoesNotContain("SorterOpen", opcodes);
    }

    [Fact]
    public void InnerJoinFilter()
    {
        var count = DbHelper.ColumnTimeout(_conn, "SELECT COUNT(*) FROM emp e JOIN dept d ON e.dept_id = d.id WHERE d.name = 'Engineering'");
        Assert.Equal(["2"], count);
    }

    [Fact]
    public void SelectiveInnerJoinFilter_ReordersFilteredTableOuterWithOrderBy()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE events (id INTEGER PRIMARY KEY, user_id INTEGER, kind TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_events_kind_user ON events(kind, user_id)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1, 'a'), (2, 'b'), (3, 'c')");
        DbHelper.Exec(_conn, """
            INSERT INTO events VALUES
                (10, 1, 'cold'),
                (11, 2, 'hot'),
                (12, 3, 'cold')
        """);

        var rows = DbHelper.Query(_conn, """
            SELECT u.name, e.kind
            FROM users u
            JOIN events e ON u.id = e.user_id
            WHERE e.kind = 'hot'
            ORDER BY u.name
        """);

        Assert.Single(rows);
        Assert.Equal(["b", "hot"], rows[0]);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT u.name, e.kind
            FROM users u
            JOIN events e ON u.id = e.user_id
            WHERE e.kind = 'hot'
            ORDER BY u.name
        """, col: 1);

        Assert.Contains("NotExists", opcodes);
        Assert.Contains("OpenIndex", opcodes);
        Assert.Contains("SeekGE", opcodes);
        var firstOpenIndex = opcodes.IndexOf("OpenIndex");
        var firstSeek = opcodes.IndexOf("SeekGE");
        var firstProbe = opcodes.IndexOf("NotExists");
        Assert.True(firstOpenIndex >= 0);
        Assert.True(firstSeek > firstOpenIndex);
        Assert.True(firstProbe > firstSeek);
    }

    [Fact]
    public void SelectiveInnerJoinFilter_ReordersFilteredTableOuterForPlainProjection()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE events (id INTEGER PRIMARY KEY, user_id INTEGER, kind TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_events_kind_user ON events(kind, user_id)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1, 'a'), (2, 'b'), (3, 'c')");
        DbHelper.Exec(_conn, """
            INSERT INTO events VALUES
                (10, 1, 'cold'),
                (11, 2, 'hot'),
                (12, 3, 'cold')
        """);

        var rows = DbHelper.Query(_conn, """
            SELECT u.name, e.kind
            FROM users u
            JOIN events e ON u.id = e.user_id
            WHERE e.kind = 'hot'
        """);

        Assert.Single(rows);
        Assert.Equal(["b", "hot"], rows[0]);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT u.name, e.kind
            FROM users u
            JOIN events e ON u.id = e.user_id
            WHERE e.kind = 'hot'
        """, col: 1);

        Assert.Contains("NotExists", opcodes);
        Assert.Contains("OpenIndex", opcodes);
        Assert.Contains("SeekGE", opcodes);
        var firstOpenIndex = opcodes.IndexOf("OpenIndex");
        var firstSeek = opcodes.IndexOf("SeekGE");
        var firstProbe = opcodes.IndexOf("NotExists");
        Assert.True(firstOpenIndex >= 0);
        Assert.True(firstSeek > firstOpenIndex);
        Assert.True(firstProbe > firstSeek);
    }

    [Fact]
    public void SelectiveInnerJoinInFilter_UsesOuterIndexMultiPointScan()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE events (id INTEGER PRIMARY KEY, user_id INTEGER, kind TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_events_kind_user ON events(kind, user_id)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1, 'a'), (2, 'b'), (3, 'c'), (4, 'd')");
        DbHelper.Exec(_conn, """
            INSERT INTO events VALUES
                (10, 1, 'cold'),
                (11, 2, 'hot'),
                (12, 3, 'warm'),
                (13, 4, 'cold')
        """);

        var rows = DbHelper.Query(_conn, """
            SELECT u.name, e.kind
            FROM users u
            JOIN events e ON u.id = e.user_id
            WHERE e.kind IN ('hot', 'warm')
            ORDER BY u.name
        """);

        Assert.Equal(2, rows.Count);
        Assert.Equal(["b", "hot"], rows[0]);
        Assert.Equal(["c", "warm"], rows[1]);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT u.name, e.kind
            FROM users u
            JOIN events e ON u.id = e.user_id
            WHERE e.kind IN ('hot', 'warm')
            ORDER BY u.name
        """, col: 1);

        Assert.Contains("OpenEphemeral", opcodes);
        Assert.Contains("OpenIndex", opcodes);
        Assert.Contains("SeekGE", opcodes);
        Assert.Contains("IdxGT", opcodes);
        int firstNotExists = opcodes.IndexOf("NotExists");
        int innerRowidProbe = opcodes.IndexOf("MustBeInt");
        Assert.True(firstNotExists >= 0);
        Assert.True(innerRowidProbe >= 0);
        Assert.True(firstNotExists > innerRowidProbe);
    }

    [Fact]
    public void CompositeIndexJoinProbe_UsesAllJoinKeyColumns()
    {
        DbHelper.Exec(_conn, "CREATE TABLE left_rows (id INTEGER PRIMARY KEY, a INTEGER, b INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE right_rows (id INTEGER PRIMARY KEY, a INTEGER, b INTEGER, value TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_right_ab_value ON right_rows(a, b, value)");
        DbHelper.Exec(_conn, "INSERT INTO left_rows VALUES (1, 1, 10), (2, 1, 20), (3, 2, 10)");
        DbHelper.Exec(_conn, """
            INSERT INTO right_rows VALUES
                (10, 1, 10, 'a10'),
                (11, 1, 20, 'a20'),
                (12, 1, 30, 'a30'),
                (13, 2, 10, 'b10')
        """);

        var rows = DbHelper.Query(_conn, """
            SELECT l.id, r.value
            FROM left_rows l
            JOIN right_rows r ON r.a = l.a AND r.b = l.b
            ORDER BY l.id
        """);

        Assert.Equal(3, rows.Count);
        Assert.Equal(["1", "a10"], rows[0]);
        Assert.Equal(["2", "a20"], rows[1]);
        Assert.Equal(["3", "b10"], rows[2]);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT l.id, r.value
            FROM left_rows l
            JOIN right_rows r ON r.a = l.a AND r.b = l.b
            ORDER BY l.id
        """, col: 1);

        Assert.Contains("OpenIndex", opcodes);
        Assert.Contains("SeekGE", opcodes);
        Assert.Contains("IdxGT", opcodes);
    }

    [Fact]
    public void CompositeIndexJoinProbe_NonCoveringProjectionUsesCoveredIndexColumns()
    {
        DbHelper.Exec(_conn, "CREATE TABLE left_mixed (id INTEGER PRIMARY KEY, a INTEGER, b INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE right_mixed (id INTEGER PRIMARY KEY, a INTEGER, b INTEGER, value TEXT, notes TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_right_mixed_ab_value ON right_mixed(a, b, value)");
        DbHelper.Exec(_conn, "INSERT INTO left_mixed VALUES (1, 1, 10), (2, 1, 20), (3, 1, 30)");
        DbHelper.Exec(_conn, """
            INSERT INTO right_mixed VALUES
                (10, 1, 10, 'a10', 'x'),
                (11, 1, 20, 'a20', 'much-longer-note-20'),
                (12, 1, 30, 'a30', 'mid')
        """);

        var rows = DbHelper.Query(_conn, """
            SELECT r.a, r.b, r.notes
            FROM left_mixed l
            JOIN right_mixed r ON r.a = l.a AND r.b = l.b
        """);

        Assert.Equal(3, rows.Count);
        Assert.Equal(["1", "10", "x"], rows[0]);
        Assert.Equal(["1", "20", "much-longer-note-20"], rows[1]);
        Assert.Equal(["1", "30", "mid"], rows[2]);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT r.a, r.b, r.notes
            FROM left_mixed l
            JOIN right_mixed r ON r.a = l.a AND r.b = l.b
        """, col: 1);

        Assert.Contains("NotExists", opcodes);
        var explainRows = DbHelper.Query(_conn, """
            EXPLAIN
            SELECT r.a, r.b, r.notes
            FROM left_mixed l
            JOIN right_mixed r ON r.a = l.a AND r.b = l.b
        """);
        Assert.Contains(explainRows, r => r.Length > 6 && r[1] == "NotExists" && (r[6] == "2" || r[6] == "4"));

        int fastColumnCount = 0;
        foreach (var opcode in opcodes)
            if (opcode == "FastColumn")
                fastColumnCount++;
        Assert.Equal(1, fastColumnCount);
    }

    [Fact]
    public void CompositeIndexJoinProbe_SeesRowsInsertedAfterExactSeek()
    {
        DbHelper.Exec(_conn, "CREATE TABLE left_cache (id INTEGER PRIMARY KEY, a INTEGER, b INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE right_cache (id INTEGER PRIMARY KEY, a INTEGER, b INTEGER, value TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_right_cache_ab_value ON right_cache(a, b, value)");
        DbHelper.Exec(_conn, "INSERT INTO left_cache VALUES (1, 1, 10), (2, 1, 20)");
        DbHelper.Exec(_conn, "INSERT INTO right_cache VALUES (10, 1, 10, 'a10')");

        var first = DbHelper.Query(_conn, """
            SELECT r.value
            FROM left_cache l
            JOIN right_cache r ON r.a = l.a AND r.b = l.b
            ORDER BY r.value
        """);

        Assert.Single(first);
        Assert.Equal(["a10"], first[0]);

        DbHelper.Exec(_conn, "INSERT INTO right_cache VALUES (11, 1, 20, 'a20')");

        var second = DbHelper.Query(_conn, """
            SELECT r.value
            FROM left_cache l
            JOIN right_cache r ON r.a = l.a AND r.b = l.b
            ORDER BY r.value
        """);

        Assert.Equal(2, second.Count);
        Assert.Equal(["a10"], second[0]);
        Assert.Equal(["a20"], second[1]);
    }

    [Fact]
    public void JoinOuterRowidEquality_SeeksOuterTable()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE events (id INTEGER PRIMARY KEY, user_id INTEGER, kind TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1, 'a'), (2, 'b'), (3, 'c')");
        DbHelper.Exec(_conn, """
            INSERT INTO events VALUES
                (10, 1, 'cold'),
                (11, 2, 'hot'),
                (12, 3, 'warm')
        """);

        var rows = DbHelper.Query(_conn, """
            SELECT e.id, u.name
            FROM events e
            JOIN users u ON u.id = e.user_id
            WHERE e.id = 11
        """);

        Assert.Single(rows);
        Assert.Equal(["11", "b"], rows[0]);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT e.id, u.name
            FROM events e
            JOIN users u ON u.id = e.user_id
            WHERE e.id = 11
        """, col: 1);

        Assert.Contains("SeekGE", opcodes);
    }

    [Fact]
    public void JoinOuterRowidRange_SeeksOuterTable()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE events (id INTEGER PRIMARY KEY, user_id INTEGER, kind TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1, 'a'), (2, 'b'), (3, 'c'), (4, 'd')");
        DbHelper.Exec(_conn, """
            INSERT INTO events VALUES
                (10, 1, 'cold'),
                (11, 2, 'hot'),
                (12, 3, 'warm'),
                (13, 4, 'cool')
        """);

        var rows = DbHelper.Query(_conn, """
            SELECT e.id, u.name
            FROM events e
            JOIN users u ON u.id = e.user_id
            WHERE e.id >= 11 AND e.id < 13
            ORDER BY e.id
        """);

        Assert.Equal(2, rows.Count);
        Assert.Equal(["11", "b"], rows[0]);
        Assert.Equal(["12", "c"], rows[1]);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT e.id, u.name
            FROM events e
            JOIN users u ON u.id = e.user_id
            WHERE e.id >= 11 AND e.id < 13
            ORDER BY e.id
        """, col: 1);

        Assert.Contains("SeekGE", opcodes);
        Assert.DoesNotContain("Lt", opcodes);
    }

    [Fact]
    public void PreparedRowidRangeJoin_ReusesPayloadLayoutAndInvalidatesAfterUpdate()
    {
        DbHelper.Exec(_conn, "CREATE TABLE cached_users (id INTEGER PRIMARY KEY, name TEXT, note TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE cached_events (id INTEGER PRIMARY KEY, user_id INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO cached_users VALUES (1, 'one', 'x'), (2, 'two', 'y')");
        DbHelper.Exec(_conn, "INSERT INTO cached_events VALUES (10, 1), (11, 2), (12, 1), (13, 2)");

        using var command = _conn.CreateCommand();
        command.CommandText = """
            SELECT e.id, u.name
            FROM cached_events e
            JOIN cached_users u ON u.id = e.user_id
            WHERE e.id >= 10 AND e.id < 14
            ORDER BY e.id
        """;
        command.Prepare();

        List<string> ReadNames()
        {
            var names = new List<string>();
            using var reader = command.ExecuteReader();
            while (reader.Read())
                names.Add(reader.GetString(1)!);
            return names;
        }

        Assert.Equal(["one", "two", "one", "two"], ReadNames());
        Assert.Equal(["one", "two", "one", "two"], ReadNames());

        DbHelper.Exec(_conn, "UPDATE cached_users SET name = 'updated' WHERE id = 1");

        Assert.Equal(["updated", "two", "updated", "two"], ReadNames());
    }

    [Fact]
    public void SelectiveInnerJoinFilter_CoveringOuterIndexAvoidsOuterTableLookup()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE events (id INTEGER PRIMARY KEY, user_id INTEGER, kind TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_events_kind_user ON events(kind, user_id)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1, 'a'), (2, 'b'), (3, 'c')");
        DbHelper.Exec(_conn, """
            INSERT INTO events VALUES
                (10, 1, 'cold'),
                (11, 2, 'hot'),
                (12, 3, 'cold')
        """);

        var rows = DbHelper.Query(_conn, """
            SELECT u.name, e.kind
            FROM users u
            JOIN events e ON u.id = e.user_id
            WHERE e.kind = 'hot'
            ORDER BY u.name
        """);

        Assert.Single(rows);
        Assert.Equal(["b", "hot"], rows[0]);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT u.name, e.kind
            FROM users u
            JOIN events e ON u.id = e.user_id
            WHERE e.kind = 'hot'
            ORDER BY u.name
        """, col: 1);

        int notExistsCount = 0;
        for (int i = 0; i < opcodes.Count; i++)
            if (opcodes[i] == "NotExists")
                notExistsCount++;

        Assert.Contains("OpenIndex", opcodes);
        Assert.Contains("SeekGE", opcodes);
        Assert.Equal(1, notExistsCount);
    }

    [Fact]
    public void SelectiveThreeTableInnerJoin_ReordersFilteredMiddleTableFirst()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE events (id INTEGER PRIMARY KEY, user_id INTEGER, kind TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE kinds (kind TEXT, label TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_events_kind_user ON events(kind, user_id)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_kinds_kind ON kinds(kind)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1, 'a'), (2, 'b'), (3, 'c')");
        DbHelper.Exec(_conn, """
            INSERT INTO events VALUES
                (10, 1, 'cold'),
                (11, 2, 'hot'),
                (12, 3, 'cold')
        """);
        DbHelper.Exec(_conn, "INSERT INTO kinds VALUES ('cold', 'Cold'), ('hot', 'Hot')");

        var rows = DbHelper.Query(_conn, """
            SELECT u.name, k.label, e.kind
            FROM users u
            JOIN events e ON u.id = e.user_id
            JOIN kinds k ON k.kind = e.kind
            WHERE e.kind = 'hot'
            ORDER BY u.name
        """);

        Assert.Single(rows);
        Assert.Equal(["b", "Hot", "hot"], rows[0]);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT u.name, k.label, e.kind
            FROM users u
            JOIN events e ON u.id = e.user_id
            JOIN kinds k ON k.kind = e.kind
            WHERE e.kind = 'hot'
            ORDER BY u.name
        """, col: 1);

        var firstSeek = opcodes.IndexOf("SeekGE");
        var firstProbe = opcodes.IndexOf("NotExists");
        Assert.True(firstSeek >= 0);
        Assert.True(firstProbe > firstSeek);
    }

    [Fact]
    public void InnerIndexProbe_CoveringIndexAvoidsInnerTableLookup()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE events (id INTEGER PRIMARY KEY, user_id INTEGER, kind TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_events_user_kind ON events(user_id, kind)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1, 'a'), (2, 'b'), (3, 'c')");
        DbHelper.Exec(_conn, """
            INSERT INTO events VALUES
                (10, 1, 'cold'),
                (11, 2, 'hot'),
                (12, 3, 'warm')
        """);

        var rows = DbHelper.Query(_conn, """
            SELECT u.name, e.kind
            FROM users u
            JOIN events e ON e.user_id = u.id
            WHERE u.id = 2
            ORDER BY e.kind
        """);

        Assert.Single(rows);
        Assert.Equal(["b", "hot"], rows[0]);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT u.name, e.kind
            FROM users u
            JOIN events e ON e.user_id = u.id
            WHERE u.id = 2
            ORDER BY e.kind
        """, col: 1);

        int notExistsCount = 0;
        for (int i = 0; i < opcodes.Count; i++)
            if (opcodes[i] == "NotExists")
                notExistsCount++;

        Assert.Contains("OpenIndex", opcodes);
        Assert.Contains("SeekGE", opcodes);
        Assert.Equal(0, notExistsCount);
    }

    [Fact]
    public void AggregateInnerIndexProbe_CoveringIndexAvoidsInnerTableLookup()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE events (id INTEGER PRIMARY KEY, user_id INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_events_user_amount ON events(user_id, amount)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1, 'a'), (2, 'b'), (3, 'c')");
        DbHelper.Exec(_conn, """
            INSERT INTO events VALUES
                (10, 1, 5),
                (11, 2, 7),
                (12, 2, 11),
                (13, 3, 13)
        """);

        var rows = DbHelper.Query(_conn, """
            SELECT e.user_id, SUM(e.amount)
            FROM users u
            JOIN events e ON e.user_id = u.id
            GROUP BY e.user_id
            HAVING e.user_id = 2
        """);

        Assert.Single(rows);
        Assert.Equal(["2", "18"], rows[0]);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT e.user_id, SUM(e.amount)
            FROM users u
            JOIN events e ON e.user_id = u.id
            GROUP BY e.user_id
            HAVING e.user_id = 2
        """, col: 1);

        int notExistsCount = 0;
        for (int i = 0; i < opcodes.Count; i++)
            if (opcodes[i] == "NotExists")
                notExistsCount++;

        Assert.Contains("OpenIndex", opcodes);
        Assert.Contains("SeekGE", opcodes);
        Assert.Equal(0, notExistsCount);
    }

    [Fact]
    public void AggregateJoin_UsesOuterIndexScanForSelectiveOuterWhere()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE events (id INTEGER PRIMARY KEY, user_id INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_users_name ON users(name)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_events_user_amount ON events(user_id, amount)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1, 'a'), (2, 'b'), (3, 'c')");
        DbHelper.Exec(_conn, """
            INSERT INTO events VALUES
                (10, 1, 5),
                (11, 2, 7),
                (12, 2, 11),
                (13, 3, 13)
        """);

        var rows = DbHelper.Query(_conn, """
            SELECT e.user_id, SUM(e.amount)
            FROM users u
            JOIN events e ON e.user_id = u.id
            WHERE u.name = 'b'
            GROUP BY e.user_id
        """);

        Assert.Single(rows);
        Assert.Equal(["2", "18"], rows[0]);

        var explain = DbHelper.Query(_conn, """
            EXPLAIN
            SELECT e.user_id, SUM(e.amount)
            FROM users u
            JOIN events e ON e.user_id = u.id
            WHERE u.name = 'b'
            GROUP BY e.user_id
        """);

        var opcodes = new List<string>(explain.Count);
        for (int i = 0; i < explain.Count; i++)
            opcodes.Add(explain[i][1]);

        Assert.Contains("OpenIndex", opcodes);
        Assert.Contains("SeekGE", opcodes);

        int notExistsCount = 0;
        for (int i = 0; i < opcodes.Count; i++)
            if (opcodes[i] == "NotExists")
                notExistsCount++;

        int firstTableRewind = explain.FindIndex(r => r.Length > 2 && r[1] == "Rewind" && r[2] == "0");
        int firstSeek = opcodes.IndexOf("SeekGE");
        Assert.True(firstSeek >= 0);
        Assert.True(firstTableRewind < 0 || firstSeek < firstTableRewind);
        Assert.Equal(0, notExistsCount);
    }

    [Fact]
    public void AggregateJoin_UsesOuterIndexMultiPointScanForSelectiveOuterInWhere()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE events (id INTEGER PRIMARY KEY, user_id INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_users_name ON users(name)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_events_user_amount ON events(user_id, amount)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1, 'a'), (2, 'b'), (3, 'c')");
        DbHelper.Exec(_conn, """
            INSERT INTO events VALUES
                (10, 1, 5),
                (11, 2, 7),
                (12, 2, 11),
                (13, 3, 13)
        """);

        var rows = DbHelper.Query(_conn, """
            SELECT e.user_id, SUM(e.amount)
            FROM users u
            JOIN events e ON e.user_id = u.id
            WHERE u.name IN ('b', 'c')
            GROUP BY e.user_id
            ORDER BY e.user_id
        """);

        Assert.Equal(2, rows.Count);
        Assert.Equal(["2", "18"], rows[0]);
        Assert.Equal(["3", "13"], rows[1]);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT e.user_id, SUM(e.amount)
            FROM users u
            JOIN events e ON e.user_id = u.id
            WHERE u.name IN ('b', 'c')
            GROUP BY e.user_id
            ORDER BY e.user_id
        """, col: 1);

        Assert.Contains("OpenEphemeral", opcodes);
        Assert.Contains("OpenIndex", opcodes);
        Assert.Contains("SeekGE", opcodes);
        Assert.Contains("IdxGT", opcodes);
    }

    [Fact]
    public void AggregateJoin_UsesOuterRowidRangeScanForSelectiveOuterWhere()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE events (id INTEGER PRIMARY KEY, user_id INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1, 'a'), (2, 'b'), (3, 'c'), (4, 'd')");
        DbHelper.Exec(_conn, """
            INSERT INTO events VALUES
                (10, 1, 5),
                (11, 2, 7),
                (12, 3, 11),
                (13, 4, 13)
        """);

        var rows = DbHelper.Query(_conn, """
            SELECT e.user_id, SUM(e.amount)
            FROM events e
            JOIN users u ON u.id = e.user_id
            WHERE e.id >= 11 AND e.id < 13
            GROUP BY e.user_id
            ORDER BY e.user_id
        """);

        Assert.Equal(2, rows.Count);
        Assert.Equal(["2", "7"], rows[0]);
        Assert.Equal(["3", "11"], rows[1]);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT e.user_id, SUM(e.amount)
            FROM events e
            JOIN users u ON u.id = e.user_id
            WHERE e.id >= 11 AND e.id < 13
            GROUP BY e.user_id
            ORDER BY e.user_id
        """, col: 1);

        Assert.Contains("SeekGE", opcodes);
    }

    [Fact]
    public void GroupedAggregateJoin_UsesRowidJoinGroupFastPathForSelectiveOuterWhere()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE events (id INTEGER PRIMARY KEY, user_id INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1, 'a'), (2, 'b'), (3, 'c'), (4, 'd')");
        DbHelper.Exec(_conn, """
            INSERT INTO events VALUES
                (10, 1, 5),
                (11, 2, 7),
                (12, 2, 11),
                (13, 4, 13)
        """);

        var rows = DbHelper.Query(_conn, """
            SELECT u.name, COUNT(*), SUM(e.amount)
            FROM events e
            JOIN users u ON u.id = e.user_id
            WHERE e.id >= 11 AND e.id < 13
            GROUP BY u.name
        """);

        Assert.Single(rows);
        Assert.Equal(["b", "2", "18"], rows[0]);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT u.name, COUNT(*), SUM(e.amount)
            FROM events e
            JOIN users u ON u.id = e.user_id
            WHERE e.id >= 11 AND e.id < 13
            GROUP BY u.name
        """, col: 1);

        Assert.Contains("RowidJoinGroupLabelCountSum", opcodes);
        Assert.Contains("RowidJoinGroupRewind", opcodes);
        Assert.Contains("RowidJoinGroupLoad", opcodes);
        Assert.Contains("RowidJoinGroupNext", opcodes);
        Assert.DoesNotContain("SorterOpen", opcodes);
        Assert.DoesNotContain("SorterData", opcodes);
        Assert.DoesNotContain("GroupAggStep", opcodes);
        Assert.DoesNotContain("AggStep", opcodes);
    }

    [Fact]
    public void AggregateJoinWithoutGroupBy_UsesOuterRowidRangeScanForSelectiveOuterWhere()
    {
        DbHelper.Exec(_conn, "CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE events (id INTEGER PRIMARY KEY, user_id INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "INSERT INTO users VALUES (1, 'a'), (2, 'b'), (3, 'c'), (4, 'd')");
        DbHelper.Exec(_conn, """
            INSERT INTO events VALUES
                (10, 1, 5),
                (11, 2, 7),
                (12, 3, 11),
                (13, 4, 13)
        """);

        var rows = DbHelper.Query(_conn, """
            SELECT SUM(e.amount)
            FROM events e
            JOIN users u ON u.id = e.user_id
            WHERE e.id >= 11 AND e.id < 13
        """);

        Assert.Single(rows);
        Assert.Equal(["18"], rows[0]);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT SUM(e.amount)
            FROM events e
            JOIN users u ON u.id = e.user_id
            WHERE e.id >= 11 AND e.id < 13
        """, col: 1);

        Assert.Contains("RowidJoinSum", opcodes);
        Assert.DoesNotContain("IfNot", opcodes);

        var explainRows = DbHelper.Query(_conn, """
            EXPLAIN
            SELECT SUM(e.amount)
            FROM events e
            JOIN users u ON u.id = e.user_id
            WHERE e.id >= 11 AND e.id < 13
        """);
        Assert.Contains(explainRows, r => r.Length > 1 && r[1] == "RowidJoinSum");

        var innerRowidRows = DbHelper.Query(_conn, """
            SELECT SUM(u.id)
            FROM events e
            JOIN users u ON u.id = e.user_id
            WHERE e.id >= 11 AND e.id < 13
        """);
        Assert.Equal(["5"], innerRowidRows[0]);

        var innerRowidExplainRows = DbHelper.Query(_conn, """
            EXPLAIN
            SELECT SUM(u.id)
            FROM events e
            JOIN users u ON u.id = e.user_id
            WHERE e.id >= 11 AND e.id < 13
        """);
        Assert.Contains(innerRowidExplainRows, r => r.Length > 6 && r[1] == "NotExists" && r[6] == "4");
    }

    [Fact]
    public void ThreeWayAggregateJoin_ScansFactAndRowidProbesDimensions()
    {
        DbHelper.Exec(_conn, "CREATE TABLE customers (id INTEGER PRIMARY KEY, region TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE products (id INTEGER PRIMARY KEY, category TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE orders (id INTEGER PRIMARY KEY, customer_id INTEGER, product_id INTEGER, total INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_orders_customer_id ON orders(customer_id)");
        DbHelper.Exec(_conn, "INSERT INTO customers VALUES (10,'east'),(20,'west')");
        DbHelper.Exec(_conn, "INSERT INTO products VALUES (100,'tools'),(200,'books')");
        DbHelper.Exec(_conn, "INSERT INTO orders VALUES (1,10,100,75),(2,10,200,40),(3,20,100,80)");

        var rows = DbHelper.Query(_conn, @"
            SELECT c.region, p.category, COUNT(*) cnt, SUM(o.total) total
            FROM customers c
            JOIN orders o ON c.id = o.customer_id
            JOIN products p ON o.product_id = p.id
            WHERE o.total > 50
            GROUP BY c.region, p.category
            ORDER BY total DESC");

        Assert.Equal(2, rows.Count);
        Assert.Equal(["west", "tools", "1", "80"], rows[0]);
        Assert.Equal(["east", "tools", "1", "75"], rows[1]);

        var explain = DbHelper.Query(_conn, @"
            EXPLAIN
            SELECT c.region, p.category, COUNT(*) cnt, SUM(o.total) total
            FROM customers c
            JOIN orders o ON c.id = o.customer_id
            JOIN products p ON o.product_id = p.id
            WHERE o.total > 50
            GROUP BY c.region, p.category
            ORDER BY total DESC");

        Assert.DoesNotContain(explain, r => r.Any(c => c.Contains("idx_orders_customer_id", StringComparison.OrdinalIgnoreCase)));
        Assert.Contains(explain, r => r.Any(c => c == "GroupAggStep"));
        Assert.True(explain.Count(r => r.Any(c => c == "NotExists")) >= 2);

        var firstFilterJump = explain.FindIndex(r =>
            r.Length > 3 && r[1] == "Column" && r[2] == "0" && r[3] == "3");
        var firstDimensionProbe = explain.FindIndex(r => r.Any(c => c == "NotExists"));
        Assert.True(firstFilterJump >= 0);
        Assert.True(firstDimensionProbe > firstFilterJump);
    }

    [Fact]
    public void AnalyzedSmallInnerRowidJoin_UsesImmediatePayloadCache()
    {
        DbHelper.Exec(_conn, "CREATE TABLE fact (id INTEGER PRIMARY KEY, dim_id INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE dim (id INTEGER PRIMARY KEY, label TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO dim VALUES (1, 'one'), (2, 'two'), (3, 'three')");
        DbHelper.Exec(_conn, "INSERT INTO fact VALUES (1, 1), (2, 2), (3, 3), (4, 1), (5, 2), (6, 3)");
        DbHelper.Exec(_conn, "ANALYZE");

        var rows = DbHelper.Query(_conn, """
            EXPLAIN
            SELECT f.id, d.label
            FROM fact f
            JOIN dim d ON d.id = f.dim_id
        """);

        Assert.Contains(rows, r => r.Length > 6 && r[1] == "NotExists" && r[6] == "2");
    }

    [Fact]
    public void CompositeIndexJoinCoveringProjection_StreamsCachedIndexRegisters()
    {
        DbHelper.Exec(_conn, "CREATE TABLE bench(id INTEGER PRIMARY KEY, category INTEGER, amount INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE lookup_pair(category INTEGER, bucket INTEGER, label TEXT, notes TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_lookup_pair_category_bucket_label ON lookup_pair(category, bucket, label)");
        DbHelper.Exec(_conn, "INSERT INTO lookup_pair VALUES (1, 0, 'p10', 'n10'), (2, 0, 'p20', 'n20'), (1, 1, 'p11', 'n11')");
        DbHelper.Exec(_conn, "INSERT INTO bench VALUES (1, 1, 50), (2, 2, 60), (3, 1, 140)");

        var rows = DbHelper.Query(_conn, """
            SELECT p.category, p.bucket, p.label
            FROM bench b
            JOIN lookup_pair p ON p.category = b.category AND p.bucket = (b.amount / 100)
            WHERE b.id < 2000
        """);

        Assert.Equal(3, rows.Count);

        var opcodes = DbHelper.Column(_conn, """
            EXPLAIN
            SELECT p.category, p.bucket, p.label
            FROM bench b
            JOIN lookup_pair p ON p.category = b.category AND p.bucket = (b.amount / 100)
            WHERE b.id < 2000
        """, col: 1);

        Assert.Contains("OpenIndex", opcodes);
        Assert.DoesNotContain("IdxRowid", opcodes);
        Assert.DoesNotContain("NotExists", opcodes);
        Assert.DoesNotContain("SCopy", opcodes);
    }

    [Fact]
    public void RepeatedCompositeIndexProbe_PreservesDuplicatesAndInvalidatesAfterInsert()
    {
        DbHelper.Exec(_conn, "CREATE TABLE adaptive_left(id INTEGER PRIMARY KEY, a INTEGER, b INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE adaptive_right(id INTEGER PRIMARY KEY, a INTEGER, b INTEGER, value TEXT)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_adaptive_right_ab_value ON adaptive_right(a, b, value)");
        DbHelper.Exec(_conn, "INSERT INTO adaptive_right VALUES (1, 7, 9, 'first'), (2, 7, 9, 'second')");
        DbHelper.Exec(_conn, "BEGIN");
        for (int i = 1; i <= 40; i++)
            DbHelper.Exec(_conn, $"INSERT INTO adaptive_left VALUES ({i}, 7, 9)");
        DbHelper.Exec(_conn, "COMMIT");

        const string query = """
            SELECT r.value
            FROM adaptive_left l
            JOIN adaptive_right r ON r.a = l.a AND r.b = l.b
        """;

        Assert.Equal(80, DbHelper.Query(_conn, query).Count);
        var promoted = _conn.Schema.FindIndex("idx_adaptive_right_ab_value")!;
        Assert.True(promoted.StorageCurrent);

        DbHelper.Exec(_conn, "INSERT INTO adaptive_right VALUES (3, 7, 9, 'third')");
        Assert.False(_conn.Schema.FindIndex("idx_adaptive_right_ab_value")!.StorageCurrent);
        Assert.Equal(120, DbHelper.Query(_conn, query).Count);
    }

    [Fact]
    public void RepeatedCompositeIndexProbe_DoesNotMaterializeIndexAboveBound()
    {
        DbHelper.Exec(_conn, "CREATE TABLE bounded_left(id INTEGER PRIMARY KEY, a INTEGER, b INTEGER)");
        DbHelper.Exec(_conn, "CREATE TABLE bounded_right(id INTEGER PRIMARY KEY, a INTEGER, b INTEGER)");
        DbHelper.Exec(_conn, "CREATE INDEX idx_bounded_right_ab ON bounded_right(a, b)");
        DbHelper.Exec(_conn, "BEGIN");
        for (int i = 1; i <= 40; i++)
            DbHelper.Exec(_conn, $"INSERT INTO bounded_left VALUES ({i}, 1, 1)");
        for (int i = 1; i <= 1025; i++)
            DbHelper.Exec(_conn, $"INSERT INTO bounded_right VALUES ({i}, {i}, {i})");
        DbHelper.Exec(_conn, "COMMIT");

        var rows = DbHelper.Query(_conn, """
            SELECT r.id
            FROM bounded_left l
            JOIN bounded_right r ON r.a = l.a AND r.b = l.b
        """);

        Assert.Equal(40, rows.Count);
        var index = _conn.Schema.FindIndex("idx_bounded_right_ab")!;
        Assert.False(index.StorageCurrent);
        Assert.Empty(index.Entries);
    }
}

public sealed class RightJoinTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public RightJoinTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE a(id INT, v TEXT)");
        DbHelper.Exec(_conn, "CREATE TABLE b(id INT, w TEXT)");
        DbHelper.Exec(_conn, "INSERT INTO a VALUES(1,'a1'),(2,'a2')");
        DbHelper.Exec(_conn, "INSERT INTO b VALUES(2,'b2'),(3,'b3')");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void RightJoin_IncludesUnmatchedRight()
    {
        var rows = DbHelper.Column(_conn,
            "SELECT b.id FROM a RIGHT JOIN b ON a.id=b.id ORDER BY b.id");
        Assert.Equal(new[] { "2", "3" }, rows);
    }

    [Fact]
    public void RightJoin_NullLeftForUnmatched()
    {
        var r = DbHelper.Scalar(_conn,
            "SELECT a.v FROM a RIGHT JOIN b ON a.id=b.id WHERE b.id=3");
        Assert.Null(r);
    }
}

public sealed class FullOuterJoinTests : IDisposable
{
    private readonly string _tempDir;
    private readonly SatsaviConnection _conn;

    public FullOuterJoinTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"SatsaviDB_Test_{Guid.NewGuid()}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "test.satsavi");
        _conn = DbHelper.OpenFile(dbPath);
        DbHelper.Exec(_conn, "CREATE TABLE a(id INT)");
        DbHelper.Exec(_conn, "CREATE TABLE b(id INT)");
        DbHelper.Exec(_conn, "INSERT INTO a VALUES(1),(2)");
        DbHelper.Exec(_conn, "INSERT INTO b VALUES(2),(3)");
    }

    public void Dispose()
    {
        try { _conn?.Dispose(); }
        catch { }

        try { DbHelper.DeleteDirectoryRecursive(_tempDir); }
        catch { }
    }

    [Fact]
    public void FullOuterJoin_AllRows()
    {
        var r = DbHelper.Scalar(_conn,
            "SELECT COUNT(*) FROM a FULL OUTER JOIN b ON a.id=b.id");
        Assert.Equal("3", r);
    }
}
