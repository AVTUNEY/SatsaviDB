using SatsaviDB.Execution;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class VdbeOpcodeCatalogTests
{
    [Fact]
    public void CatalogContainsEveryDistinctOpcodeValue()
    {
        var expected = Enum.GetValues<Opcode>().Distinct().OrderBy(static op => (int)op);
        var actual = OpcodeCatalog.All.Select(static item => item.Opcode)
            .OrderBy(static op => (int)op);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public void CatalogRejectsUnknownOpcodeValues()
    {
        Assert.False(OpcodeCatalog.TryGet((Opcode)19, out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => OpcodeCatalog.Get((Opcode)int.MaxValue));
    }

    [Theory]
    [InlineData((int)Opcode.OpenRead)]
    [InlineData((int)Opcode.OpenWrite)]
    [InlineData((int)Opcode.SorterOpen)]
    [InlineData((int)Opcode.OpenIndex)]
    public void CursorDeclarationMetadataIsCentralized(int opcode)
        => Assert.True(OpcodeCatalog.Get((Opcode)opcode).DeclaresCursor);

    [Theory]
    [InlineData((int)Opcode.FtsInsert)]
    [InlineData((int)Opcode.RTreeScan)]
    [InlineData((int)Opcode.FkCheck2)]
    [InlineData((int)Opcode.GetUnmatchedOuterRow)]
    public void UnsupportedMetadataIsCentralized(int opcode)
        => Assert.False(OpcodeCatalog.Get((Opcode)opcode).Supported);
}
