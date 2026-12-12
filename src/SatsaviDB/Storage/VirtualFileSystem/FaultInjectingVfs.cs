namespace SatsaviDB.IO;

internal enum FaultIoOperation
{
    Open,
    Delete,
    Access,
    Read,
    Write,
    Truncate,
    Sync,
    FileSize,
    Lock,
    Unlock,
    CheckReservedLock,
    FileControl,
    ShmMap,
    ShmLock,
    ShmBarrier,
    ShmUnmap,
    Fetch,
    Unfetch,
}

internal enum FaultIoEffect
{
    ReturnError,
    ShortRead,
    ShortWrite,
    TornWrite,
}

internal enum FaultFileRole
{
    Any,
    MainDatabase,
    MainJournal,
    Wal,
    WalIndex,
    Temporary,
    SuperJournal,
}

internal sealed record FaultIoRule(
    FaultIoOperation Operation,
    int Occurrence = 1,
    FaultFileRole FileRole = FaultFileRole.Any,
    FaultIoEffect Effect = FaultIoEffect.ReturnError,
    ResultCode ResultCode = ResultCode.IoErr,
    int PartialBytes = 0,
    bool OnlyWhenGrowing = false);

internal readonly record struct FaultIoEvent(
    long Sequence,
    int Seed,
    string JournalMode,
    string DurabilityMode,
    FaultIoOperation Operation,
    FaultFileRole FileRole,
    string? Path,
    OpenFlags OpenFlags,
    long Offset,
    int RequestedBytes,
    int ActualBytes,
    bool IsGrowth,
    bool Injected,
    FaultIoEffect? Effect,
    ResultCode ResultCode);

internal sealed class FaultInjectingVfs : IVirtualFileSystem
{
    private readonly IVirtualFileSystem _inner;
    private readonly object _gate = new();
    private readonly List<FaultIoEvent> _events = [];
    private FaultIoRule? _rule;
    private long _sequence;
    private int _matchingOperations;

    internal FaultInjectingVfs(IVirtualFileSystem inner, int seed = 0,
        string journalMode = "unknown", string durabilityMode = "unknown")
    {
        _inner = inner;
        Seed = seed;
        JournalMode = journalMode;
        DurabilityMode = durabilityMode;
    }

    public string Name => "fault-" + _inner.Name;
    public int MaxPathLength => _inner.MaxPathLength;
    internal int Seed { get; }
    internal string JournalMode { get; set; }
    internal string DurabilityMode { get; set; }
    internal bool FaultInjected { get; private set; }

    internal IReadOnlyList<FaultIoEvent> Events
    {
        get { lock (_gate) return _events.ToArray(); }
    }

    internal void Arm(FaultIoRule rule)
    {
        if (rule.Occurrence <= 0)
            throw new ArgumentOutOfRangeException(nameof(rule), "Occurrence must be positive.");
        lock (_gate)
        {
            _rule = rule;
            _matchingOperations = 0;
            FaultInjected = false;
        }
    }

    internal void Disarm()
    {
        lock (_gate)
        {
            _rule = null;
            _matchingOperations = 0;
        }
    }

    internal void ClearLog()
    {
        lock (_gate)
        {
            _events.Clear();
            _sequence = 0;
        }
    }

    public ResultCode Open(string? path, OpenFlags flags, out IVirtualFile? file,
        out OpenFlags flagsOut)
    {
        var role = Classify(path, flags);
        var request = Start(FaultIoOperation.Open, role, path, flags);
        if (request.Inject)
        {
            file = null;
            flagsOut = flags;
            Complete(request, request.Rule!.ResultCode);
            return request.Rule.ResultCode;
        }

        var rc = _inner.Open(path, flags, out var opened, out flagsOut);
        file = opened == null ? null : new FaultInjectingFile(opened, this, path, flagsOut, role);
        Complete(request, rc);
        return rc;
    }

    public ResultCode Delete(string path, bool syncDir)
    {
        var request = Start(FaultIoOperation.Delete, Classify(path, 0), path, 0);
        if (request.Inject)
        {
            Complete(request, request.Rule!.ResultCode);
            return request.Rule.ResultCode;
        }
        var rc = _inner.Delete(path, syncDir);
        Complete(request, rc);
        return rc;
    }

    public ResultCode Access(string path, AccessType access, out bool result)
    {
        var request = Start(FaultIoOperation.Access, Classify(path, 0), path, 0);
        if (request.Inject)
        {
            result = false;
            Complete(request, request.Rule!.ResultCode);
            return request.Rule.ResultCode;
        }
        var rc = _inner.Access(path, access, out result);
        Complete(request, rc);
        return rc;
    }

    public ResultCode FullPathname(string path, out string fullPath) =>
        _inner.FullPathname(path, out fullPath);
    public ResultCode Randomness(Span<byte> buf) => _inner.Randomness(buf);
    public int Sleep(int microseconds) => _inner.Sleep(microseconds);
    public ResultCode CurrentTimeInt64(out long unixMs) => _inner.CurrentTimeInt64(out unixMs);
    public int GetLastError() => _inner.GetLastError();

    private PendingOperation Start(FaultIoOperation operation, FaultFileRole role,
        string? path, OpenFlags flags, long offset = 0, int requestedBytes = 0,
        bool isGrowth = false)
    {
        lock (_gate)
        {
            long sequence = ++_sequence;
            var rule = _rule;
            bool matches = rule != null && rule.Operation == operation &&
                (rule.FileRole == FaultFileRole.Any || rule.FileRole == role) &&
                (!rule.OnlyWhenGrowing || isGrowth);
            bool inject = false;
            if (matches)
            {
                _matchingOperations++;
                inject = !FaultInjected && _matchingOperations == rule!.Occurrence;
                if (inject) FaultInjected = true;
            }
            return new PendingOperation(sequence, operation, role, path, flags,
                offset, requestedBytes, isGrowth, inject, inject ? rule : null);
        }
    }

    private void Complete(PendingOperation operation, ResultCode result,
        int actualBytes = 0)
    {
        lock (_gate)
        {
            _events.Add(new FaultIoEvent(operation.Sequence, Seed, JournalMode,
                DurabilityMode, operation.Operation, operation.FileRole,
                operation.Path, operation.OpenFlags, operation.Offset,
                operation.RequestedBytes, actualBytes, operation.IsGrowth,
                operation.Inject, operation.Rule?.Effect, result));
        }
    }

    private static FaultFileRole Classify(string? path, OpenFlags flags)
    {
        if ((flags & OpenFlags.MainDb) != 0) return FaultFileRole.MainDatabase;
        if ((flags & OpenFlags.SuperJournal) != 0) return FaultFileRole.SuperJournal;
        if ((flags & OpenFlags.MainJournal) != 0) return FaultFileRole.MainJournal;
        if ((flags & OpenFlags.Wal) != 0) return FaultFileRole.Wal;
        if ((flags & (OpenFlags.TempDb | OpenFlags.TempJournal | OpenFlags.TransientDb)) != 0)
            return FaultFileRole.Temporary;
        if (path?.EndsWith("-wal", StringComparison.OrdinalIgnoreCase) == true)
            return FaultFileRole.Wal;
        if (path?.EndsWith("-shm", StringComparison.OrdinalIgnoreCase) == true)
            return FaultFileRole.WalIndex;
        if (path?.EndsWith("-journal", StringComparison.OrdinalIgnoreCase) == true)
            return FaultFileRole.MainJournal;
        if (path != null && SatsaviDB.Storage.MultiDatabaseCommit.IsSuperJournalPath(path))
            return FaultFileRole.SuperJournal;
        return FaultFileRole.Any;
    }

    private readonly record struct PendingOperation(long Sequence,
        FaultIoOperation Operation, FaultFileRole FileRole, string? Path,
        OpenFlags OpenFlags, long Offset, int RequestedBytes, bool IsGrowth,
        bool Inject, FaultIoRule? Rule);

    private sealed class FaultInjectingFile(
        IVirtualFile inner,
        FaultInjectingVfs owner,
        string? path,
        OpenFlags flags,
        FaultFileRole role) : IVirtualFile
    {
        public int SectorSize => inner.SectorSize;
        public DeviceCharacteristics DeviceCharacteristics => inner.DeviceCharacteristics;

        public ResultCode Read(Span<byte> buf, int count, long offset)
        {
            var request = owner.Start(FaultIoOperation.Read, role, path, flags,
                offset, count);
            if (!request.Inject)
            {
                var rc = inner.Read(buf, count, offset);
                owner.Complete(request, rc, rc == ResultCode.OK ? count : 0);
                return rc;
            }

            var rule = request.Rule!;
            if (rule.Effect == FaultIoEffect.ShortRead)
            {
                int partial = PartialCount(rule, count);
                var innerRc = inner.Read(buf, partial, offset);
                if (partial < count) buf.Slice(partial, count - partial).Clear();
                var rc = innerRc == ResultCode.OK
                    ? (ResultCode)ExtendedResultCode.IoErrShortRead
                    : innerRc;
                owner.Complete(request, rc, innerRc == ResultCode.OK ? partial : 0);
                return rc;
            }

            owner.Complete(request, rule.ResultCode);
            return rule.ResultCode;
        }

        public ResultCode Write(ReadOnlySpan<byte> buf, int count, long offset)
        {
            bool growth = IsGrowth(offset + count);
            var request = owner.Start(FaultIoOperation.Write, role, path, flags,
                offset, count, growth);
            if (!request.Inject)
            {
                var rc = inner.Write(buf, count, offset);
                owner.Complete(request, rc, rc == ResultCode.OK ? count : 0);
                return rc;
            }

            var rule = request.Rule!;
            if (rule.Effect == FaultIoEffect.ShortWrite)
            {
                int partial = PartialCount(rule, count);
                var innerRc = inner.Write(buf, partial, offset);
                var rc = innerRc == ResultCode.OK ? rule.ResultCode : innerRc;
                owner.Complete(request, rc, innerRc == ResultCode.OK ? partial : 0);
                return rc;
            }
            if (rule.Effect == FaultIoEffect.TornWrite)
            {
                int fragment = PartialCount(rule, count);
                fragment = Math.Min(fragment, Math.Max(1, count / 2));
                var firstRc = inner.Write(buf, fragment, offset);
                int written = firstRc == ResultCode.OK ? fragment : 0;
                if (firstRc == ResultCode.OK && count > fragment * 2)
                {
                    var lastRc = inner.Write(buf.Slice(count - fragment), fragment,
                        offset + count - fragment);
                    if (lastRc == ResultCode.OK) written += fragment;
                    else firstRc = lastRc;
                }
                var rc = firstRc == ResultCode.OK ? rule.ResultCode : firstRc;
                owner.Complete(request, rc, written);
                return rc;
            }

            owner.Complete(request, rule.ResultCode);
            return rule.ResultCode;
        }

        public ResultCode Truncate(long size)
        {
            bool growth = IsGrowth(size);
            var request = owner.Start(FaultIoOperation.Truncate, role, path, flags,
                requestedBytes: 0, offset: size, isGrowth: growth);
            if (request.Inject)
            {
                owner.Complete(request, request.Rule!.ResultCode);
                return request.Rule.ResultCode;
            }
            var rc = inner.Truncate(size);
            owner.Complete(request, rc);
            return rc;
        }

        public ResultCode Sync(SyncFlags syncFlags) => ExecuteSimple(
            FaultIoOperation.Sync, () => inner.Sync(syncFlags));

        public ResultCode FileSize(out long size)
        {
            var request = owner.Start(FaultIoOperation.FileSize, role, path, flags);
            if (request.Inject)
            {
                size = 0;
                owner.Complete(request, request.Rule!.ResultCode);
                return request.Rule.ResultCode;
            }
            var rc = inner.FileSize(out size);
            owner.Complete(request, rc);
            return rc;
        }

        public ResultCode Lock(LockType lockType) => ExecuteSimple(
            FaultIoOperation.Lock, () => inner.Lock(lockType));
        public ResultCode Unlock(LockType lockType) => ExecuteSimple(
            FaultIoOperation.Unlock, () => inner.Unlock(lockType));

        public ResultCode CheckReservedLock(out bool reserved)
        {
            var request = owner.Start(FaultIoOperation.CheckReservedLock, role, path, flags);
            if (request.Inject)
            {
                reserved = false;
                owner.Complete(request, request.Rule!.ResultCode);
                return request.Rule.ResultCode;
            }
            var rc = inner.CheckReservedLock(out reserved);
            owner.Complete(request, rc);
            return rc;
        }

        public ResultCode FileControl(int op, object? arg) => ExecuteSimple(
            FaultIoOperation.FileControl, () => inner.FileControl(op, arg));

        public ResultCode ShmMap(int region, int regionSize, bool extend,
            out Memory<byte> memory)
        {
            var request = owner.Start(FaultIoOperation.ShmMap, role, path, flags,
                requestedBytes: regionSize, isGrowth: extend);
            if (request.Inject)
            {
                memory = Memory<byte>.Empty;
                owner.Complete(request, request.Rule!.ResultCode);
                return request.Rule.ResultCode;
            }
            var rc = inner.ShmMap(region, regionSize, extend, out memory);
            owner.Complete(request, rc, rc == ResultCode.OK ? memory.Length : 0);
            return rc;
        }

        public ResultCode ShmLock(int offset, int count, ShmLockFlags lockFlags) =>
            ExecuteSimple(FaultIoOperation.ShmLock,
                () => inner.ShmLock(offset, count, lockFlags));
        public void ShmBarrier()
        {
            var request = owner.Start(FaultIoOperation.ShmBarrier, role, path, flags);
            if (request.Inject)
            {
                owner.Complete(request, request.Rule!.ResultCode);
                throw SatsaviException.FromResultCode(request.Rule.ResultCode,
                    "Injected shared-memory barrier fault");
            }
            inner.ShmBarrier();
            owner.Complete(request, ResultCode.OK);
        }
        public ResultCode ShmUnmap(bool deleteFlag) => ExecuteSimple(
            FaultIoOperation.ShmUnmap, () => inner.ShmUnmap(deleteFlag));

        public ResultCode Fetch(long offset, int count, out Memory<byte> memory)
        {
            var request = owner.Start(FaultIoOperation.Fetch, role, path, flags,
                offset, count);
            if (request.Inject)
            {
                memory = Memory<byte>.Empty;
                owner.Complete(request, request.Rule!.ResultCode);
                return request.Rule.ResultCode;
            }
            var rc = inner.Fetch(offset, count, out memory);
            owner.Complete(request, rc, rc == ResultCode.OK ? memory.Length : 0);
            return rc;
        }

        public ResultCode Unfetch(long offset, Memory<byte> memory) => ExecuteSimple(
            FaultIoOperation.Unfetch, () => inner.Unfetch(offset, memory));

        public void Dispose() => inner.Dispose();

        private ResultCode ExecuteSimple(FaultIoOperation operation,
            Func<ResultCode> execute)
        {
            var request = owner.Start(operation, role, path, flags);
            if (request.Inject)
            {
                owner.Complete(request, request.Rule!.ResultCode);
                return request.Rule.ResultCode;
            }
            var rc = execute();
            owner.Complete(request, rc);
            return rc;
        }

        private bool IsGrowth(long requestedEnd)
        {
            var rc = inner.FileSize(out long size);
            return rc == ResultCode.OK && requestedEnd > size;
        }

        private static int PartialCount(FaultIoRule rule, int count)
        {
            if (count <= 1) return count;
            int requested = rule.PartialBytes > 0 ? rule.PartialBytes : count / 2;
            return Math.Clamp(requested, 1, count - 1);
        }
    }
}
