using System;
using System.Collections.Generic;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class HashJoinRowidDifferentialTests : IDisposable
{
    private readonly SqliteDifferentialPair _db = new();

    public HashJoinRowidDifferentialTests()
    {
        _db.Exec(
            "CREATE TABLE a(id INTEGER PRIMARY KEY, k)",
            "CREATE TABLE b(id INTEGER PRIMARY KEY, k)",
            "INSERT INTO a VALUES (0, 5), (1, 6), (-3, 7), (4, NULL), (5, 8)",
            "INSERT INTO b VALUES (-1, 5), (0, 5), (1, 5), (2, 6), (-9223372036854775808, 7), (3, NULL)");
    }

    public void Dispose() => _db.Dispose();

    public static IEnumerable<object[]> Queries()
    {
        yield return ["SELECT a.id, b.id FROM a JOIN b ON a.k = b.k"];
        yield return ["SELECT a.id, b.id FROM a LEFT JOIN b ON a.k = b.k"];
        yield return ["SELECT a.id, b.id FROM b JOIN a ON a.k = b.k"];
        yield return ["SELECT a.id, b.id FROM b LEFT JOIN a ON a.k = b.k"];
        yield return ["SELECT a.k, count(*) FROM a JOIN b ON a.k = b.k GROUP BY a.k"];
        yield return ["SELECT a.id, b.id FROM a JOIN b ON a.k = b.k AND b.id = 0"];
        yield return ["SELECT a.id FROM a WHERE EXISTS (SELECT 1 FROM b WHERE b.k = a.k AND b.id = 0)"];
    }

    [Theory]
    [MemberData(nameof(Queries))]
    public void JoinsReturnRowsWithZeroAndNegativeRowids(string sql)
    {
        _db.AssertSameRowsUnordered(sql);
        _db.Exec("CREATE INDEX b_k ON b(k)", "CREATE INDEX a_k ON a(k)", "ANALYZE");
        _db.AssertSameRowsUnordered(sql);
    }
}
