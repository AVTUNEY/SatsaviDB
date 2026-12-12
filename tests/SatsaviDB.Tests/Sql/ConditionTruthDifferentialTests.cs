using System.Collections.Generic;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ConditionTruthDifferentialTests
{
    public static IEnumerable<object[]> Values()
    {
        foreach (string value in new[] { "0.5", "-0.25", "0.0", "1e-300", "'0.5'", "'0.0'", "'abc'", "' 1'", "' 0.5x'", "'1abc'", "'.5'", "x'302e35'", "x'31'", "x'61'", "''", "NULL", "0", "7", "1e30", "'1e-5'" })
            yield return [value];
    }

    [Theory]
    [MemberData(nameof(Values))]
    public void ConditionsUseTheNumericValue(string value)
    {
        SqliteScriptDifferential.AssertSameTranscript(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, v)",
            $"INSERT INTO t VALUES(1, {value})",
            "CREATE TABLE u(id INTEGER PRIMARY KEY)",
            "INSERT INTO u VALUES(1)",
            $"SELECT 1 WHERE {value}",
            $"SELECT 1 WHERE NOT {value}",
            "SELECT id FROM t WHERE v",
            "SELECT id FROM t WHERE NOT v",
            "SELECT id FROM t WHERE v AND id = 1",
            "SELECT id FROM t WHERE v OR id = 2",
            "SELECT v AND 1, v OR 0, NOT v, v IS TRUE, v IS FALSE, v IS NOT TRUE, v IS NOT FALSE FROM t",
            "SELECT CASE WHEN v THEN 'yes' ELSE 'no' END, iif(v, 'y', 'n') FROM t",
            "SELECT count(*) FILTER (WHERE v) FROM t",
            "SELECT t.id FROM t JOIN u ON v",
            "SELECT t.id, u.id FROM t LEFT JOIN u ON v",
            "SELECT id, count(*) FROM t GROUP BY id HAVING max(v)",
            "UPDATE t SET id = 5 WHERE v",
            "SELECT id FROM t",
            "DELETE FROM t WHERE v",
            "SELECT count(*) FROM t");
    }

    public static IEnumerable<object[]> UntrackedFilters()
    {
        foreach (string access in new[] { "id = 2", "id IN (1, 2, 3)", "id BETWEEN 1 AND 4", "id >= 2", "k = 1", "k > 0", "k IN (0, 1)", "k = 1 AND n > 1", "k = 1 AND id < 4", "k IS NULL", "id = ?1", "s LIKE 'a%'", "u = 'u2'" })
        {
            foreach (string filter in new[] { "v", "NOT v", "n - 2", "(v OR n = 3)", "v IS TRUE", "v IS NOT TRUE", "coalesce(v, 1)", "CASE WHEN v THEN n ELSE 0 END", "EXISTS (SELECT 1 FROM t x WHERE x.id = t.id AND x.v)", "'1'", "0", "abs(v)", "v IN (SELECT x.v FROM t x)", "-v" })
                yield return [access, filter];
        }
    }

    [Theory]
    [MemberData(nameof(UntrackedFilters))]
    public void FiltersThatAreNotComparisons_ApplyToEveryAccessPath(string access, string filter)
    {
        access = access.Replace("?1", "2");
        using var db = new SqliteDifferentialPair();
        db.Exec(
            "CREATE TABLE t(id INTEGER PRIMARY KEY, k, n, v, s TEXT, u UNIQUE)",
            "INSERT INTO t VALUES (1, 1, 1, 1, 'abc', 'u1'), (2, 1, 2, 0, 'abd', 'u2'), (3, 1, 3, NULL, 'b', 'u3'), (4, 0, 4, 1, 'a', 'u4'), (5, NULL, 5, 0, 'a', 'u5'), (6, NULL, 6, 1, NULL, 'u6')");
        foreach (string index in new[] { "SELECT 1", "CREATE INDEX t_k ON t(k)", "CREATE INDEX t_knv ON t(k, n, v)", "CREATE INDEX t_s ON t(s)", "ANALYZE" })
        {
            if (index != "SELECT 1")
                db.Exec(index);
            foreach (string where in new[] { $"{filter} AND {access}", $"{access} AND {filter}" })
            {
                db.AssertSameRowsUnordered($"SELECT id, v FROM t WHERE {where}");
                db.AssertSameRowsUnordered($"SELECT k, n, v FROM t WHERE {where}");
                db.AssertSameRows($"SELECT id FROM t WHERE {where} ORDER BY n DESC LIMIT 3");
                db.AssertSameRows($"SELECT count(*), sum(n), max(v) FROM t WHERE {where}");
                db.AssertSameRowsUnordered($"SELECT k, count(*) FROM t WHERE {where} GROUP BY k");
                db.AssertSameRowsUnordered($"SELECT t.id, o.id FROM t JOIN t o ON o.id = t.n WHERE {where.Replace("id ", "t.id ").Replace("k ", "t.k ").Replace("u ", "t.u ").Replace("s LIKE", "t.s LIKE").Replace("x.t.id", "x.id").Replace("n - 2", "t.n - 2").Replace("n > 1", "t.n > 1").Replace("NOT v", "NOT t.v").Replace("(v OR n", "(t.v OR t.n").Replace("v IS", "t.v IS").Replace("(v, 1)", "(t.v, 1)").Replace("WHEN v THEN n", "WHEN t.v THEN t.n").Replace("v AND", "t.v AND").Replace("AND v", "AND t.v").Replace("x.t.v", "x.v").Replace("t.t.", "t.").Replace("abs(v)", "abs(t.v)").Replace("v IN (S", "t.v IN (S").Replace("-v", "-t.v").Replace("t.t.", "t.")}");
            }
        }

        db.Exec($"UPDATE t SET n = n + 100 WHERE {filter} AND {access}");
        db.AssertSameRows("SELECT * FROM t ORDER BY id");
        db.Exec($"DELETE FROM t WHERE {filter} AND {access}");
        db.AssertSameRows("SELECT * FROM t ORDER BY id");
    }
}
