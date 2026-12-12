using System.Buffers.Binary;
using System.Text;
using SatsaviDB.IO;

namespace SatsaviDB.Storage;

internal sealed partial class Pager
{
    private const int MaxSuperJournalNameBytes = 4096;
    private string? _superJournalPath;

    internal IVirtualFileSystem Vfs => _vfs;

    internal bool HasWriteTransaction => _state >= PagerState.Writer_Locked;

    internal bool CanUndoCommitPhaseOne => !_memDb && _wal == null;

    internal bool NeedsSuperJournal =>
        !_memDb && _wal == null && _state >= PagerState.Writer_Locked &&
        _journalMode is JournalMode.Delete or JournalMode.Persist or JournalMode.Truncate &&
        (_flags & PagerFlags.SynchronousMask) != PagerFlags.SynchronousOff &&
        _jfd != null && _jfd is not InMemoryJournalFile;

    internal IReadOnlyList<string> SavepointNames
    {
        get
        {
            var names = new List<string>(_savepoints.Count);
            foreach (var savepoint in _savepoints)
            {
                if (savepoint.Name != null)
                    names.Add(savepoint.Name);
            }
            return names;
        }
    }

    private ResultCode WriteSuperJournalTrailer(string superJournal)
    {
        if (_jfd == null || _jfd is InMemoryJournalFile)
            return ResultCode.OK;
        byte[] name = Encoding.UTF8.GetBytes(superJournal);
        if (name.Length == 0 || name.Length > MaxSuperJournalNameBytes)
            return ResultCode.CantOpen;
        byte[] trailer = new byte[SuperJournalTrailer.HeaderSize + name.Length];
        SuperJournalTrailer.Magic.CopyTo(trailer, 0);
        BinaryPrimitives.WriteInt32BigEndian(trailer.AsSpan(SuperJournalTrailer.LengthOffset), name.Length);
        BinaryPrimitives.WriteUInt32BigEndian(trailer.AsSpan(SuperJournalTrailer.ChecksumOffset), Checksum(name));
        name.CopyTo(trailer, SuperJournalTrailer.HeaderSize);
        var rc = _jfd.Write(trailer, trailer.Length, _journalOff);
        if (rc != ResultCode.OK)
            return rc;
        _superJournalPath = superJournal;
        PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterSuperJournalTrailerWrite);
        return ResultCode.OK;
    }

    private static ResultCode ReadSuperJournalTrailer(IVirtualFile journal, long offset, long fileSize,
        out string? superJournal)
    {
        superJournal = null;
        if (offset < 0 || fileSize - offset < SuperJournalTrailer.HeaderSize)
            return ResultCode.OK;
        Span<byte> header = stackalloc byte[SuperJournalTrailer.HeaderSize];
        var rc = journal.Read(header, header.Length, offset);
        if (rc != ResultCode.OK)
            return (int)rc == ExtendedResultCode.IoErrShortRead ? ResultCode.OK : rc;
        if (!header[..SuperJournalTrailer.Magic.Length].SequenceEqual(SuperJournalTrailer.Magic))
            return ResultCode.OK;
        int length = BinaryPrimitives.ReadInt32BigEndian(header[SuperJournalTrailer.LengthOffset..]);
        uint checksum = BinaryPrimitives.ReadUInt32BigEndian(header[SuperJournalTrailer.ChecksumOffset..]);
        if (length <= 0 || length > MaxSuperJournalNameBytes ||
            fileSize - offset - SuperJournalTrailer.HeaderSize < length)
            return ResultCode.Corrupt;
        byte[] name = new byte[length];
        rc = journal.Read(name, length, offset + SuperJournalTrailer.HeaderSize);
        if (rc != ResultCode.OK)
            return ResultCode.Corrupt;
        if (Checksum(name) != checksum)
            return ResultCode.Corrupt;
        superJournal = Encoding.UTF8.GetString(name);
        return ResultCode.OK;
    }

    private bool IsCommittedBySuperJournal(out ResultCode rc)
    {
        rc = ResultCode.OK;
        if (_superJournalPath == null || _state != PagerState.Writer_Finished)
            return false;
        rc = _vfs.Access(_superJournalPath, AccessType.Exists, out bool exists);
        return rc == ResultCode.OK && !exists;
    }

    internal ResultCode DeleteSuperJournalIfUnreferenced(string? superJournal)
    {
        if (superJournal == null)
            return ResultCode.OK;
        var rc = _vfs.Access(superJournal, AccessType.Exists, out bool exists);
        if (rc != ResultCode.OK || !exists)
            return rc;
        rc = ReadSuperJournalChildren(superJournal, out List<string> children);
        if (rc != ResultCode.OK)
            return rc;
        foreach (string child in children)
        {
            rc = JournalReferencesSuperJournal(child, superJournal, out bool referenced);
            if (rc != ResultCode.OK)
                return rc;
            if (referenced)
                return ResultCode.OK;
        }
        return _vfs.Delete(superJournal, false);
    }

    private ResultCode ReadSuperJournalChildren(string superJournal, out List<string> children)
    {
        children = new List<string>();
        var rc = _vfs.Open(superJournal, OpenFlags.ReadOnly | OpenFlags.SuperJournal, out IVirtualFile? file, out _);
        if (rc != ResultCode.OK || file == null)
            return rc;
        try
        {
            rc = file.FileSize(out long size);
            if (rc != ResultCode.OK)
                return rc;
            if (size <= 0)
                return ResultCode.OK;
            if (size > int.MaxValue)
                return ResultCode.Corrupt;
            byte[] content = new byte[size];
            rc = file.Read(content, (int)size, 0);
            if (rc != ResultCode.OK)
                return rc;
            int start = 0;
            for (int i = 0; i < content.Length; i++)
            {
                if (content[i] != 0)
                    continue;
                if (i > start)
                    children.Add(Encoding.UTF8.GetString(content, start, i - start));
                start = i + 1;
            }
            return ResultCode.OK;
        }
        finally
        {
            file.Dispose();
        }
    }

    private ResultCode JournalReferencesSuperJournal(string journalPath, string superJournal, out bool referenced)
    {
        referenced = false;
        var rc = _vfs.Access(journalPath, AccessType.Exists, out bool exists);
        if (rc != ResultCode.OK || !exists)
            return rc;
        rc = _vfs.Open(journalPath, OpenFlags.ReadOnly | OpenFlags.MainJournal, out IVirtualFile? journal, out _);
        if (rc != ResultCode.OK || journal == null)
        {
            referenced = true;
            return ResultCode.OK;
        }
        try
        {
            rc = journal.FileSize(out long fileSize);
            if (rc != ResultCode.OK || fileSize < JournalHeader.Size)
                return rc;
            Span<byte> header = stackalloc byte[JournalHeader.Size];
            rc = journal.Read(header, JournalHeader.Size, 0);
            if (rc != ResultCode.OK)
            {
                referenced = true;
                return ResultCode.OK;
            }
            if (!TryReadJournalHeader(header, out int records, out _, out uint pageSize) || records <= 0)
                return ResultCode.OK;
            long trailerOffset = JournalHeader.Size + (long)records * (8 + pageSize);
            rc = ReadSuperJournalTrailer(journal, trailerOffset, fileSize, out string? named);
            if (rc != ResultCode.OK)
            {
                referenced = true;
                return ResultCode.OK;
            }
            referenced = string.Equals(named, superJournal, StringComparison.Ordinal);
            return ResultCode.OK;
        }
        finally
        {
            journal.Dispose();
        }
    }
}

internal static class SuperJournalTrailer
{
    internal static readonly byte[] Magic = "SVSUPRJ1"u8.ToArray();
    internal const int LengthOffset = 8;
    internal const int ChecksumOffset = 12;
    internal const int HeaderSize = 16;
}
