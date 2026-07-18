using SatsaviDB.Infrastructure.Memory;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class EphemeralRecordArenaTests
{
    [Fact]
    public void StoresCommittedSlicesAcrossChunks()
    {
        var arena = new EphemeralRecordArena();
        for (int i = 0; i < 2000; i++)
        {
            var record = arena.Allocate(48);
            record.WritableSpan.Fill((byte)(i % 251));
            arena.Commit(record);
        }

        Assert.Equal(2000, arena.Count);
        for (int i = 0; i < arena.Count; i++)
        {
            ReadOnlySpan<byte> record = arena.GetSpan(i);
            Assert.Equal(48, record.Length);
            Assert.Equal((byte)(i % 251), record[0]);
            Assert.Equal((byte)(i % 251), record[^1]);
        }

        arena.Reset();
        Assert.Equal(0, arena.Count);
    }

    [Fact]
    public void DedicatedLargeRecordDoesNotInvalidateOtherSlices()
    {
        var arena = new EphemeralRecordArena();
        var first = arena.Allocate(16);
        first.WritableSpan.Fill(7);
        arena.Commit(first);
        var large = arena.Allocate(40_000);
        large.WritableSpan.Fill(11);
        arena.Commit(large);
        var last = arena.Allocate(16);
        last.WritableSpan.Fill(13);
        arena.Commit(last);

        Assert.Equal((byte)7, arena.GetSpan(0)[0]);
        Assert.Equal((byte)11, arena.GetSpan(1)[^1]);
        Assert.Equal((byte)13, arena.GetSpan(2)[0]);

        arena.Reset();
    }

    [Fact]
    public void UncommittedCandidateIsNotAddressableAsRow()
    {
        var arena = new EphemeralRecordArena();
        _ = arena.Allocate(32);

        Assert.Equal(0, arena.Count);

        arena.Reset();
    }

    [Fact]
    public void DiscardedSmallCandidateReusesChunkSpace()
    {
        var arena = new EphemeralRecordArena();
        var discarded = arena.Allocate(32);
        arena.DiscardLast(discarded);
        var replacement = arena.Allocate(32);

        Assert.Same(discarded.Buffer, replacement.Buffer);
        Assert.Equal(discarded.Offset, replacement.Offset);

        arena.Reset();
    }

    [Fact]
    public void DiscardedDedicatedCandidateIsNotCommitted()
    {
        var arena = new EphemeralRecordArena();
        var discarded = arena.Allocate(40_000);
        arena.DiscardLast(discarded);

        Assert.Equal(0, arena.Count);

        arena.Reset();
    }
}
