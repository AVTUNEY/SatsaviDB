using SatsaviDB.Execution;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class MemOwnershipTests
{
    [Fact]
    public void SetStringSpan_DoesNotWriteIntoAnArrayTheMemDoesNotOwn()
    {
        byte[] callerArray = [1, 2, 3, 4, 5, 6, 7, 8];
        var mem = new Mem();
        mem.SetBlob(callerArray, callerArray.Length);

        mem.SetStringSpan("xyz"u8);

        Assert.Equal(new byte[] { 1, 2, 3, 4, 5, 6, 7, 8 }, callerArray);
        Assert.Equal("xyz"u8.ToArray(), mem.Z.AsSpan(0, mem.N).ToArray());
    }

    [Fact]
    public void PrepareBlobWrite_DoesNotReturnAnArrayTheMemDoesNotOwn()
    {
        byte[] callerArray = [9, 9, 9, 9];
        var mem = new Mem();
        mem.SetString(callerArray, callerArray.Length);

        Span<byte> destination = mem.PrepareBlobWrite(4);
        destination.Fill(0);

        Assert.Equal(new byte[] { 9, 9, 9, 9 }, callerArray);
    }

    [Fact]
    public void DecodingNullIntoAStaticAlias_ReleasesTheAliasBeforeTheNextText()
    {
        byte[] shared = "aa"u8.ToArray();
        var mem = new Mem();
        mem.Z = shared;
        mem.N = shared.Length;
        mem.Flags = MemFlags.Str | MemFlags.Static | MemFlags.Term;

        VdbeMem.SerialGet(ReadOnlySpan<byte>.Empty, 0, ref mem);
        Assert.Null(mem.Z);
        mem.SetStringSpan("zz"u8);

        Assert.Equal("aa"u8.ToArray(), shared);
    }

    [Fact]
    public void Release_DropsTheBufferReferenceWhateverTheTypeFlags()
    {
        byte[] stale = [1, 2, 3];
        var mem = new Mem { Z = stale, N = 3, Flags = MemFlags.Int };

        mem.Release();

        Assert.Null(mem.Z);
        Assert.Equal(0, mem.N);
        Assert.Null(mem.XDel);
    }

    [Fact]
    public void OwnedBuffer_IsReusedInPlaceForTheNextValue()
    {
        var mem = new Mem();
        mem.SetStringSpan("first-value"u8);
        byte[]? owned = mem.Z;

        mem.SetStringSpan("second"u8);

        Assert.Same(owned, mem.Z);
        Assert.True((mem.Flags & MemFlags.Dyn) != 0);
        mem.Release();
    }
}
