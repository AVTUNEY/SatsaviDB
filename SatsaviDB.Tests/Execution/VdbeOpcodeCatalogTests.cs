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
    [InlineData(Opcode.OpenRead)]
    [InlineData(Opcode.OpenWrite)]
    [InlineData(Opcode.SorterOpen)]
    [InlineData(Opcode.OpenIndex)]
    public void CursorDeclarationMetadataIsCentralized(Opcode opcode)
        => Assert.True(OpcodeCatalog.Get(opcode).DeclaresCursor);

    [Theory]
    [InlineData(Opcode.FtsInsert)]
    [InlineData(Opcode.RTreeScan)]
    [InlineData(Opcode.FkCheck2)]
    public void UnsupportedMetadataIsCentralized(Opcode opcode)
        => Assert.False(OpcodeCatalog.Get(opcode).Supported);
}
