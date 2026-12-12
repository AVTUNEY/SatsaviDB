using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using SatsaviDB.Compiler;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class StatementSerializerRoundTripTests
{
    public static IEnumerable<object[]> Corpus()
    {
        string[] statements =
        {
            "SELECT 1",
            "SELECT NULL, 1.5, 1.0, 0.25e-3, 1e300, 'it''s', X'0aFF', -7, +3, ~5, NOT 1",
            "SELECT 9223372036854775807, 2.0 * 3",
            "SELECT a, b AS bee, t.c, \"odd name\", \"select\" AS \"from\" FROM t",
            "SELECT * FROM t",
            "SELECT t.*, u.* FROM t, u",
            "SELECT DISTINCT a FROM t",
            "SELECT ALL a FROM t",
            "SELECT a FROM main.t AS x WHERE x.a = 1",
            "SELECT a + b * c - d / e % f, a || b, a & b | c, a << 2 >> 1, a -> '$.x', a ->> '$.y' FROM t",
            "SELECT a = b, a == b, a != b, a <> b, a < b, a <= b, a > b, a >= b FROM t",
            "SELECT a IS b, a IS NOT b, a IS NOT DISTINCT FROM b, a IS DISTINCT FROM b FROM t",
            "SELECT a IS NULL, a IS NOT NULL, a ISNULL, a NOTNULL FROM t",
            "SELECT a AND b OR NOT c FROM t",
            "SELECT a BETWEEN 1 AND 5, a NOT BETWEEN b AND c FROM t",
            "SELECT a IN (1, 2, 3), a NOT IN ('x'), a IN () FROM t",
            "SELECT a IN (SELECT b FROM u), a NOT IN (SELECT b FROM u WHERE u.c = t.c) FROM t",
            "SELECT a LIKE 'x%', a NOT LIKE 'y%', a LIKE 'z!%' ESCAPE '!', a GLOB 'g*', a NOT GLOB 'h*' FROM t",
            "SELECT a REGEXP 'r', a NOT REGEXP 's', a MATCH 'm' FROM t",
            "SELECT CAST(a AS TEXT), CAST(b AS INTEGER), CAST(c AS REAL), CAST(d AS BLOB), CAST(e AS NUMERIC) FROM t",
            "SELECT a COLLATE NOCASE, (a || b) COLLATE BINARY FROM t ORDER BY a COLLATE NOCASE DESC",
            "SELECT CASE WHEN a > 1 THEN 'x' WHEN a < 0 THEN 'y' ELSE 'z' END FROM t",
            "SELECT CASE a WHEN 1 THEN 'one' WHEN 2 THEN 'two' END FROM t",
            "SELECT count(*), count(DISTINCT a), sum(a) FILTER (WHERE a > 0), max(a, b), coalesce(a, b, 0) FROM t",
            "SELECT current_date, current_time, current_timestamp, random(), abs(-1)",
            "SELECT ?, ?, ?7, ?8, ?9 FROM t WHERE a = ?2",
            "SELECT (SELECT max(b) FROM u WHERE u.a = t.a) AS m FROM t",
            "SELECT a FROM t WHERE EXISTS (SELECT 1 FROM u WHERE u.a = t.a)",
            "SELECT a FROM t WHERE NOT EXISTS (SELECT 1 FROM u)",
            "SELECT a FROM t WHERE a IN (WITH w AS (SELECT 1 AS k) SELECT k FROM w)",
            "SELECT a FROM t GROUP BY a HAVING count(*) > 1 ORDER BY a DESC, b NULLS LAST LIMIT 10 OFFSET 5",
            "SELECT a FROM t ORDER BY a LIMIT 3 WITH TIES",
            "SELECT a FROM t LIMIT 2",
            "SELECT a FROM t UNION SELECT b FROM u",
            "SELECT a FROM t UNION ALL SELECT b FROM u INTERSECT SELECT c FROM v EXCEPT SELECT d FROM w ORDER BY 1 LIMIT 4",
            "WITH w AS (SELECT a FROM t) SELECT * FROM w",
            "WITH w(x, y) AS (SELECT a, b FROM t), v AS (SELECT x FROM w) SELECT x FROM v",
            "WITH RECURSIVE r(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM r WHERE n < 10) SELECT n FROM r",
            "WITH w AS (SELECT 1 AS k) SELECT k FROM w UNION ALL SELECT 2",
            "SELECT * FROM (SELECT a FROM t) AS s",
            "SELECT * FROM (WITH w AS (SELECT 1 AS k) SELECT k FROM w UNION SELECT 2) AS s",
            "SELECT * FROM (VALUES (1, 'a'), (2, 'b')) AS v(n, s)",
            "SELECT * FROM json_each('[1,2]') AS j WHERE j.value > 1",
            "SELECT * FROM generate_series(1, 10)",
            "SELECT * FROM t JOIN u ON t.a = u.a",
            "SELECT * FROM t INNER JOIN u ON t.a = u.a LEFT JOIN v ON v.b = u.b",
            "SELECT * FROM t LEFT OUTER JOIN u ON t.a = u.a",
            "SELECT * FROM t CROSS JOIN u",
            "SELECT * FROM t NATURAL JOIN u",
            "SELECT * FROM t NATURAL LEFT JOIN u",
            "SELECT * FROM t JOIN u USING (a, b)",
            "SELECT * FROM t RIGHT JOIN u ON t.a = u.a FULL OUTER JOIN v ON v.a = u.a",
            "SELECT row_number() OVER (), rank() OVER (ORDER BY a) FROM t",
            "SELECT sum(a) OVER (PARTITION BY b ORDER BY c DESC ROWS BETWEEN 2 PRECEDING AND 1 FOLLOWING) FROM t",
            "SELECT sum(a) OVER (ORDER BY c RANGE BETWEEN UNBOUNDED PRECEDING AND UNBOUNDED FOLLOWING) FROM t",
            "SELECT sum(a) OVER (ORDER BY c ROWS 3 PRECEDING) FROM t",
            "SELECT avg(a) OVER (GROUPS BETWEEN CURRENT ROW AND 1 FOLLOWING) FROM t",
            "SELECT sum(a) OVER w, max(a) OVER (w ORDER BY b) FROM t WINDOW w AS (PARTITION BY c)",
            "SELECT sum(a) OVER (ORDER BY b GROUPS BETWEEN 1 + 1 PRECEDING AND CURRENT ROW EXCLUDE CURRENT ROW) FROM t",
            "SELECT sum(a) OVER (ORDER BY b DESC NULLS FIRST ROWS 1 PRECEDING EXCLUDE GROUP), sum(a) OVER (ORDER BY b RANGE UNBOUNDED PRECEDING EXCLUDE TIES) FROM t",
            "SELECT sum(a) OVER (ORDER BY b NULLS LAST GROUPS UNBOUNDED PRECEDING EXCLUDE NO OTHERS) FROM t",
            "SELECT sum(a) OVER w, sum(a) OVER (w), sum(a) OVER (w ROWS 1 PRECEDING) FROM t WINDOW w AS (PARTITION BY c ORDER BY d)",
            "SELECT NOT a = b, NOT a NOT NULL, a = NOT b, - a NOT NULL, a & b << c, a < b = c FROM t",
            "SELECT a FROM t ORDER BY a DESC NULLS FIRST, b NULLS LAST, a + b DESC",
            "SELECT a AS x FROM t UNION ALL SELECT b FROM u ORDER BY x COLLATE NOCASE DESC NULLS FIRST, 1 NULLS LAST",
            "VALUES (1, 'a')",
            "VALUES (1, 'a'), (2, 'b')",
            "VALUES (1), (2) UNION SELECT 3 EXCEPT VALUES (4), (5)",
            "SELECT (VALUES (1)), a IN (VALUES (1), (2)) FROM t",
            "SELECT * FROM (VALUES (1), (2) UNION ALL SELECT 3)",
            "SELECT (a, b) = (1, 2), (a, b) < (c, d), (a, b) BETWEEN (1, 2) AND (3, 4), (a, b) IN ((1, 2), (3, 4)) FROM t",
            "SELECT a FROM t WHERE (a, b) IN (SELECT c, d FROM u) AND (a, b) NOT IN (VALUES (1, 2))",
            "SELECT RAISE(IGNORE), RAISE(ABORT, 'nope'), RAISE(FAIL, 'f')",
            "SELECT rowid, oid, _rowid_ FROM t",
            "SELECT 'a' || 'b' || 'c', (1 + 2) * 3, 1 + (2 * 3), -(-(5))",
            "INSERT INTO t VALUES (1, 'a'), (2, NULL)",
            "INSERT INTO main.t (a, b) VALUES (?, ?)",
            "INSERT OR REPLACE INTO t (a) VALUES (1)",
            "REPLACE INTO t (a) VALUES (1)",
            "INSERT OR IGNORE INTO t SELECT a, b FROM u WHERE b > 0",
            "INSERT INTO t (a, b) SELECT a, b FROM u UNION ALL SELECT 1, 2",
            "INSERT INTO t VALUES (1, 2), (3, 4) UNION ALL VALUES (5, 6)",
            "INSERT INTO t DEFAULT VALUES",
            "WITH w AS (SELECT 1 AS k) INSERT INTO t (a) SELECT k FROM w",
            "INSERT INTO t (a, b) VALUES (1, 2) ON CONFLICT (a) DO UPDATE SET b = excluded.b WHERE t.b < excluded.b",
            "INSERT INTO t (a, b) VALUES (1, 2) ON CONFLICT DO NOTHING",
            "INSERT INTO t (a, b) VALUES (1, 2) ON CONFLICT (a) WHERE a > 0 DO NOTHING",
            "INSERT INTO t (a) VALUES (1) RETURNING a, b AS bee, *",
            "UPDATE t SET a = a + 1, b = 'x' WHERE c IS NOT NULL",
            "UPDATE OR IGNORE main.t AS x SET a = 1 WHERE x.b = 2",
            "UPDATE t SET a = u.a FROM u WHERE u.id = t.id",
            "UPDATE t SET a = 1 ORDER BY b DESC LIMIT 5 OFFSET 1",
            "UPDATE t SET a = 1 RETURNING a",
            "WITH w AS (SELECT 1 AS k) UPDATE t SET a = (SELECT k FROM w)",
            "DELETE FROM t",
            "DELETE FROM main.t WHERE a NOT IN (SELECT a FROM u) ORDER BY a LIMIT 1",
            "DELETE FROM t WHERE a = 1 RETURNING *",
            "WITH w AS (SELECT 1 AS k) DELETE FROM t WHERE a IN (SELECT k FROM w)",
        };

        foreach (string sql in statements)
            yield return new object[] { sql };
    }

    [Theory]
    [MemberData(nameof(Corpus))]
    public void ParseSerializeParse_ProducesTheSameTree(string sql)
    {
        Statement original = new Parser(sql).ParseOne();
        string serialized = StatementSerializer.ToSql(original);
        Statement reparsed = new Parser(serialized).ParseOne();

        AssertSameTree(original, reparsed, "statement", serialized);
        Assert.Equal(serialized, StatementSerializer.ToSql(reparsed));
    }

    [Fact]
    public void NamedVariables_SerializeAsTheirParameterNumbers()
    {
        Statement original = new Parser("SELECT ?, ?, ?7, :name, @at, $dollar FROM t WHERE a = ?2").ParseOne();
        string serialized = StatementSerializer.ToSql(original);

        Assert.Equal("SELECT ?1, ?2, ?7, ?8, ?9, ?10 FROM t WHERE (a = ?2)", serialized);
    }

    [Fact]
    public void ExpressionKeys_DistinguishSemanticallyDifferentExpressions()
    {
        string[] distinct =
        {
            "count(a)", "count(DISTINCT a)", "a LIKE 'x'", "a NOT LIKE 'x'", "a IN (1)", "a NOT IN (1)",
            "a BETWEEN 1 AND 2", "a NOT BETWEEN 1 AND 2", "a = 'x'", "a = 'x' COLLATE NOCASE",
            "sum(a)", "sum(a) FILTER (WHERE a > 0)", "CAST(a AS TEXT)", "CAST(a AS INTEGER)", "1", "1.0", "t.*", "*",
        };

        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (string text in distinct)
            Assert.True(keys.Add(StatementSerializer.ExprToSql(new Parser(text).ParseExpr())), text);
    }

    private static void AssertSameTree(object? expected, object? actual, string path, string serialized)
    {
        if (expected == null || actual == null)
        {
            Assert.True(expected == null && actual == null, $"{path} differs after round trip: {serialized}");
            return;
        }

        Type type = expected.GetType();
        Assert.True(type == actual.GetType(), $"{path} type {type.Name} vs {actual.GetType().Name}: {serialized}");

        if (expected is string || type.IsPrimitive || type.IsEnum)
        {
            Assert.True(Equals(expected, actual), $"{path}: '{expected}' vs '{actual}' in {serialized}");
            return;
        }

        if (expected is IList expectedList)
        {
            var actualList = (IList)actual;
            Assert.True(expectedList.Count == actualList.Count, $"{path} count {expectedList.Count} vs {actualList.Count}: {serialized}");
            for (int i = 0; i < expectedList.Count; i++)
                AssertSameTree(expectedList[i], actualList[i], $"{path}[{i}]", serialized);
            return;
        }

        foreach (FieldInfo field in type.GetFields(BindingFlags.Instance | BindingFlags.Public))
        {
            if (IsIgnored(expected, field.Name))
                continue;
            AssertSameTree(field.GetValue(expected), field.GetValue(actual), $"{path}.{field.Name}", serialized);
        }
    }

    private static bool IsIgnored(object owner, string fieldName)
        => fieldName is "OriginalSql" or "SourceName" or "Spelling" or "DoubleQuoted" ||
           (owner is Expr { VarName: not null } && fieldName == "VarNumber");
}
