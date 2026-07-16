using System.Buffers;
using SatsaviDB.Utils.Memory;
using SatsaviDB.Vdbe;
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
}
