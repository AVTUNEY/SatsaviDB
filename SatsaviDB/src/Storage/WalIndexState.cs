namespace SatsaviDB.Storage;

internal readonly record struct WalIndexState(
    ulong Sequence,
    uint Generation,
    uint Salt1,
    uint Salt2,
    uint CommittedFrame,
    uint DatabasePages,
    uint FirstMappedFrame,
    uint MappedFrameCount)
{
    public static WalIndexState Empty => new(0, 0, 0, 0, 0, 0, 0, 0);
}

internal readonly record struct WalFrameMapEntry(uint FrameNo, uint PageNo);

internal readonly record struct WalStagedState(
    ulong Sequence,
    ulong BasePublishedSequence,
    uint Generation,
    uint Salt1,
    uint Salt2,
    uint CommittedFrame,
    uint DatabasePages,
    uint FirstMappedFrame,
    uint OwnerProcessId,
    uint CommitCount)
{
    public static WalStagedState Empty => new(0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
    public bool IsEmpty => Sequence == 0;
}

internal readonly record struct WalReaderSnapshot(
    uint Generation,
    uint MaximumFrame);

internal readonly record struct WalReaderDiagnostic(
    int Slot,
    int ProcessId,
    uint Generation,
    uint MaximumFrame,
    bool ChecksumValid);

internal readonly record struct WalIndexDiagnosticSnapshot(
    WalIndexState Published,
    WalStagedState Staged,
    IReadOnlyList<int> ProcessIds,
    IReadOnlyList<WalReaderDiagnostic> Readers,
    bool WriterLockHeld,
    bool CoordinationLockHeld);
