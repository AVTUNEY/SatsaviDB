using System;
using System.Collections.Generic;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class NullParameterDifferentialTests
{
    private static readonly string[] s_indexes =
    [
        "SELECT 1", "CREATE INDEX b_i ON b(i)", "CREATE INDEX b_ij ON b(i, j)", "CREATE INDEX b_m ON b(m)",
        "CREATE INDEX b_x ON b(i + 1)", "CREATE INDEX b_p ON b(j) WHERE i IS NULL", "ANALYZE",
    ];

    private static void Populate(SqliteDifferentialPair db)
        => db.Exec(
            "CREATE TABLE b(id INTEGER PRIMARY KEY, i, j, m TEXT, u UNIQUE)",
            "CREATE TABLE one(k INTEGER PRIMARY KEY, w)",
            "INSERT INTO one VALUES (1, 'w'), (2, NULL)",
            "INSERT INTO b VALUES (0, 0, 0, '', 'z'), (1, 1, 1, 'b1', 'a'), (2, 2, 2, 'b2', 'b'), (3, 2, NULL, NULL, NULL), (4, NULL, 4, 'b4', NULL), (5, NULL, NULL, NULL, 'e')");

    public static IEnumerable<object[]> Filters()
    {
        foreach (string filter in new[]
                 {
                     "i = ?1", "?1 = i", "i = ?1 AND j = 1", "i = ?1 AND j = ?1", "i = 2 AND j = ?1", "i = 2 AND j > ?1", "i > ?1", "i >= ?1",
                     "i < ?1", "i <= ?1", "i BETWEEN ?1 AND 5", "i BETWEEN 0 AND ?1", "i IN (?1)", "i IN (?1, 1)", "i IN (1, 2, 3, 4, ?1)",
                     "i NOT IN (?1, 1)", "i IS ?1", "i IS NOT ?1", "i <> ?1", "id = ?1", "id > ?1", "id < ?1", "id IN (?1, 2)", "id BETWEEN ?1 AND 3",
                     "m = ?1", "m LIKE ?1", "u = ?1", "i + 1 = ?1", "i = ?1 OR j = 1", "i = ?1 OR i = 2", "j = ?1 AND i IS NULL", "i = ?1 AND m",
                     "EXISTS (SELECT 1 FROM b x WHERE x.i = b.i) AND i = ?1", "i = ?1 AND id = 4", "id = 4 AND j > ?1",
                     "i = (SELECT ?1)", "i IN (SELECT ?1)", "i = ?1 AND j IN (1, 2)",
                 })
            yield return [filter];
    }

    [Theory]
    [MemberData(nameof(Filters))]
    public void ComparisonsWithParameters_MatchSqlite(string filter)
    {
        foreach (object? parameter in new object?[] { null, 2L, 1L, 0L, "2", "b2", 2.0, 1.5 })
        {
            using var db = new SqliteDifferentialPair();
            Populate(db);
            foreach (string index in s_indexes)
            {
                if (index != "SELECT 1")
                    db.Exec(index);
                db.AssertSameRows($"SELECT id, i FROM b WHERE {filter} ORDER BY id", parameter);
                db.AssertSameRows($"SELECT i FROM b WHERE {filter} ORDER BY i, id LIMIT 3", parameter);
                db.AssertSameRows($"SELECT count(*), sum(j) FROM b WHERE {filter}", parameter);
                db.AssertSameRows($"SELECT count(*) FROM b WHERE {filter}", parameter);
                db.AssertSameRows($"SELECT i, count(*) FROM b WHERE {filter} GROUP BY i ORDER BY i", parameter);
                db.AssertSameRows($"SELECT (SELECT count(*) FROM b WHERE {filter})", parameter);
                db.AssertSameRows($"SELECT max(i), min(id) FROM b WHERE {filter}", parameter);
                db.AssertSameRows($"SELECT id, k FROM b JOIN one ON k < 3 WHERE {filter} ORDER BY id, k", parameter);
                db.AssertSameRows($"SELECT id, k FROM b LEFT JOIN one ON k = j WHERE {filter} ORDER BY id, k", parameter);
                db.AssertSameRows($"SELECT i, count(*), max(w) FROM b JOIN one ON k = 1 WHERE {filter} GROUP BY i ORDER BY i", parameter);
                db.AssertSameRows($"SELECT count(*), sum(k) FROM b JOIN one ON k = 1 WHERE {filter}", parameter);
                db.AssertSameRows($"SELECT DISTINCT i FROM b WHERE {filter} ORDER BY i DESC", parameter);
            }
        }
    }

    [Theory]
    [MemberData(nameof(Filters))]
    public void UpdatesAndDeletesWithParameters_TouchTheSameRows(string filter)
    {
        foreach (string literal in new[] { "NULL", "2", "'b2'" })
        {
            string condition = filter.Replace("?1", literal, StringComparison.Ordinal);
            foreach (bool parameterized in new[] { true, false })
            {
                using var db = new SqliteDifferentialPair();
                Populate(db);
                db.Exec(s_indexes[1], s_indexes[2], s_indexes[3]);
                object? value = literal switch { "NULL" => null, "2" => 2L, _ => "b2" };
                string where = parameterized ? filter : condition;
                db.ExecWithParameter($"UPDATE b SET j = 100 + id WHERE {where}", value);
                db.AssertSameRows("SELECT * FROM b ORDER BY id");
                db.ExecWithParameter($"DELETE FROM b WHERE {where}", value);
                db.AssertSameRows("SELECT * FROM b ORDER BY id");
            }
        }
    }
}
