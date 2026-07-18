using System.Buffers;
using SatsaviDB.Infrastructure.Memory;
using SatsaviDB.Execution;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class EphemeralCursorStoreTests
{
    [Fact]
    public void SharedStoreReleasesResourcesOnlyAfterLastCursor()
    {
        var source = new VdbeCursor();
        source.EphRows = EphemeralRowListPool.Rent();
        var row = ArrayPool<byte>.Shared.Rent(16);
        ((EphemeralRowList)source.EphRows).AddPooled(row);
        source.EphRowFingerprints = [new RowFingerprint(1, 2, 1)];
        source.EphFingerprintSet = EphemeralRowFingerprintSetPool.Rent();
        source.EphFingerprintSet.Add(new RowFingerprint(1, 2, 1));

        var duplicate = new VdbeCursor();
        duplicate.ShareEphemeralRowsFrom(source);

        Assert.Equal(2, source.EphemeralStoreReferenceCount);
        Assert.Same(source.EphRows, duplicate.EphRows);
        Assert.Same(source.EphRowFingerprints, duplicate.EphRowFingerprints);
        Assert.Same(source.EphFingerprintSet, duplicate.EphFingerprintSet);

        source.ReleaseEphemeralRows();

        Assert.Null(source.EphRows);
        Assert.Single(duplicate.EphRows!);
        Assert.Equal(1, duplicate.EphemeralStoreReferenceCount);

        duplicate.ReleaseEphemeralRows();

        Assert.Null(duplicate.EphRows);
        Assert.Equal(0, duplicate.EphemeralStoreReferenceCount);
    }

    [Fact]
    public void SharedStoreMutationsAreVisibleToAllAliases()
    {
        var source = new VdbeCursor();
        source.EphRows = EphemeralRowListPool.Rent();
        var duplicate = new VdbeCursor();
        duplicate.ShareEphemeralRowsFrom(source);

        source.EphRowFingerprints = [new RowFingerprint(3, 4, 1)];
        ((EphemeralRowList)duplicate.EphRows!).AddUnpooled(new byte[8]);

        Assert.Same(source.EphRowFingerprints, duplicate.EphRowFingerprints);
        Assert.Single(source.EphRows!);

        source.ReleaseEphemeralRows();
        duplicate.ReleaseEphemeralRows();
    }

    [Fact]
    public void SharingOverExistingStoreReleasesDestinationOwnership()
    {
        var source = new VdbeCursor();
        source.EphRows = EphemeralRowListPool.Rent();
        var destination = new VdbeCursor();
        destination.EphRows = EphemeralRowListPool.Rent();

        destination.ShareEphemeralRowsFrom(source);

        Assert.Equal(2, source.EphemeralStoreReferenceCount);
        Assert.Same(source.EphRows, destination.EphRows);

        source.ReleaseEphemeralRows();
        destination.ReleaseEphemeralRows();
    }

    [Fact]
    public void SharedArenaUsesCursorLocalDecodeBuffersUntilFinalRelease()
    {
        var source = new VdbeCursor();
        source.EphRows = EphemeralRowListPool.Rent();
        EphemeralRecordArena arena = source.EnableEphemeralArena();
        EphemeralRecordSlice record = arena.Allocate(4);
        record.WritableSpan[0] = 2;
        record.WritableSpan[1] = 8;
        record.WritableSpan[2] = 0;
        record.WritableSpan[3] = 1;
        arena.Commit(record);

        var duplicate = new VdbeCursor();
        duplicate.ShareEphemeralRowsFrom(source);
        source.LoadEphemeralRow(0);
        duplicate.LoadEphemeralRow(0);

        Assert.NotSame(source.ARow, duplicate.ARow);
        Assert.Equal(source.ARow!.AsSpan(0, 4).ToArray(), duplicate.ARow!.AsSpan(0, 4).ToArray());

        source.ReleaseEphemeralRows();
        Assert.Equal((byte)2, duplicate.GetEphemeralRowSpan(0)[0]);

        duplicate.ReleaseEphemeralRows();
    }
}
