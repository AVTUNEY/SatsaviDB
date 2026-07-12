using System.Text;
using SatsaviDB.Compiler;
using SatsaviDB.Vdbe;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class ParserRecordCodecTests
{
    [Theory]
    [InlineData(1, 0)]
    [InlineData(2, 1)]
    [InlineData(3, 2)]
    [InlineData(4, 3)]
    [InlineData(5, 5)]
    [InlineData(6, 7)]
    [InlineData(7, 7)]
    [InlineData(17, 1)]
    [InlineData(18, 2)]
    public void SerialGet_TruncatedPayload_ReturnsNullWithoutThrowing(uint serialType, int suppliedBytes)
    {
        var mem = new Mem();
        var payload = new byte[suppliedBytes];

        var consumed = VdbeMem.SerialGet(payload, serialType, ref mem);

        Assert.Equal(0, consumed);
        Assert.True(VdbeMem.IsNull(mem));
    }

    [Fact]
    public void SerialGet_RepeatedShortText_ReusesCachedStaticBuffer()
    {
        var payload = Encoding.UTF8.GetBytes("category");
        var serialType = (uint)(payload.Length * 2 + 13);
        var first = new Mem();
        var second = new Mem();

        VdbeMem.SerialGet(payload, serialType, ref first);
        VdbeMem.SerialGet(payload, serialType, ref second);

        Assert.True(VdbeMem.IsStr(first));
        Assert.True(VdbeMem.IsStr(second));
        Assert.Same(first.Z, second.Z);
        Assert.Equal(payload.Length, first.N);
        Assert.Equal(payload.Length, second.N);
    }

    [Theory]
    [InlineData("SELECT id, name FROM users WHERE id = ?1")]
    [InlineData("SELECT category, COUNT(*) FROM bench GROUP BY category HAVING COUNT(*) > 1")]
    [InlineData("WITH cte AS (SELECT 1 AS x) SELECT x FROM cte")]
    public void Parser_CommonStatements_ParseWithoutThrowing(string sql)
    {
        var stmt = new Parser(sql).ParseOne();

        Assert.NotNull(stmt);
    }
}
