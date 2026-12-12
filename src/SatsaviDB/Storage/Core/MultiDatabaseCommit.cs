using System.Text;
using SatsaviDB.IO;

namespace SatsaviDB.Storage;

internal static class MultiDatabaseCommit
{
    private const string SuperJournalSuffix = "-mj";
    private const int SuperJournalRandomHexDigits = 8;
    private const int MaxSuperJournalNameAttempts = 100;

    internal static bool IsSuperJournalPath(string path)
    {
        int marker = path.Length - SuperJournalRandomHexDigits - SuperJournalSuffix.Length;
        if (marker < 1 || string.CompareOrdinal(path, marker, SuperJournalSuffix, 0, SuperJournalSuffix.Length) != 0)
            return false;
        for (int i = marker + SuperJournalSuffix.Length; i < path.Length; i++)
        {
            if (!char.IsAsciiHexDigit(path[i]))
                return false;
        }
        return true;
    }

    internal static ResultCode Commit(BTree host, IReadOnlyList<BTree> writers,
        Action<BTree, ResultCode> phaseTwoFailed, out string? abandonedSuperJournal)
    {
        abandonedSuperJournal = null;
        List<BTree> ordered = OrderForCommit(writers);
        string? superJournal = null;
        if (RequiresSuperJournal(host, ordered))
        {
            var createRc = CreateSuperJournal(host, ordered, out superJournal);
            if (createRc != ResultCode.OK)
                return createRc;
        }

        foreach (BTree writer in ordered)
        {
            string? childSuperJournal = superJournal != null && PagerOf(writer).NeedsSuperJournal
                ? superJournal
                : null;
            var rc = writer.CommitPhaseOne(childSuperJournal);
            if (rc != ResultCode.OK)
            {
                abandonedSuperJournal = superJournal;
                return rc;
            }
        }

        if (superJournal == null)
        {
            foreach (BTree writer in ordered)
            {
                var rc = writer.CommitPhaseTwo(0);
                if (rc != ResultCode.OK)
                    return rc;
            }
            return ResultCode.OK;
        }

        var deleteRc = PagerOf(host).Vfs.Delete(superJournal, true);
        if (deleteRc != ResultCode.OK)
        {
            abandonedSuperJournal = superJournal;
            return deleteRc;
        }
        PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterSuperJournalDelete);

        foreach (BTree writer in ordered)
        {
            var rc = writer.CommitPhaseTwo(0);
            if (rc == ResultCode.OK)
                continue;
            phaseTwoFailed(writer, rc);
            writer.Rollback((int)ResultCode.Abort, 0);
        }
        return ResultCode.OK;
    }

    internal static void DeleteAbandonedSuperJournal(BTree host, string superJournal)
        => PagerOf(host).DeleteSuperJournalIfUnreferenced(superJournal);

    private static List<BTree> OrderForCommit(IReadOnlyList<BTree> writers)
    {
        var ordered = new List<BTree>(writers.Count);
        foreach (BTree writer in writers)
        {
            if (PagerOf(writer).CanUndoCommitPhaseOne)
                ordered.Add(writer);
        }
        foreach (BTree writer in writers)
        {
            if (!PagerOf(writer).CanUndoCommitPhaseOne && !PagerOf(writer).IsMemdb)
                ordered.Add(writer);
        }
        foreach (BTree writer in writers)
        {
            if (PagerOf(writer).IsMemdb)
                ordered.Add(writer);
        }
        return ordered;
    }

    private static bool RequiresSuperJournal(BTree host, List<BTree> writers)
    {
        Pager hostPager = PagerOf(host);
        if (hostPager.IsMemdb || string.IsNullOrEmpty(hostPager.Filename))
            return false;
        int journaled = 0;
        foreach (BTree writer in writers)
        {
            if (PagerOf(writer).NeedsSuperJournal)
                journaled++;
        }
        return journaled > 1;
    }

    private static ResultCode CreateSuperJournal(BTree host, List<BTree> writers, out string? superJournal)
    {
        superJournal = null;
        Pager hostPager = PagerOf(host);
        IVirtualFileSystem vfs = hostPager.Vfs;
        IVirtualFile? file = null;
        string? path = null;
        Span<byte> random = stackalloc byte[SuperJournalRandomHexDigits / 2];
        for (int attempt = 0; attempt < MaxSuperJournalNameAttempts && file == null; attempt++)
        {
            var randomRc = vfs.Randomness(random);
            if (randomRc != ResultCode.OK)
                return randomRc;
            path = hostPager.Filename + SuperJournalSuffix + Convert.ToHexString(random).ToLowerInvariant();
            var accessRc = vfs.Access(path, AccessType.Exists, out bool exists);
            if (accessRc != ResultCode.OK)
                return accessRc;
            if (exists)
                continue;
            var openRc = vfs.Open(path,
                OpenFlags.ReadWrite | OpenFlags.Create | OpenFlags.Exclusive | OpenFlags.SuperJournal,
                out file, out _);
            if (openRc != ResultCode.OK)
                return openRc;
        }
        if (file == null || path == null)
            return ResultCode.Full;

        ResultCode rc;
        try
        {
            rc = WriteChildJournals(file, writers);
            if (rc == ResultCode.OK)
                rc = file.Sync(SyncFlags.Full);
        }
        finally
        {
            file.Dispose();
        }
        if (rc != ResultCode.OK)
        {
            vfs.Delete(path, false);
            return rc;
        }
        PagerCrashInjection.MaybeCrash(PagerCrashPoint.AfterSuperJournalSync);
        superJournal = path;
        return ResultCode.OK;
    }

    private static ResultCode WriteChildJournals(IVirtualFile file, List<BTree> writers)
    {
        long offset = 0;
        foreach (BTree writer in writers)
        {
            Pager pager = PagerOf(writer);
            if (!pager.NeedsSuperJournal)
                continue;
            byte[] name = Encoding.UTF8.GetBytes(pager.Journalname + "\0");
            var rc = file.Write(name, name.Length, offset);
            if (rc != ResultCode.OK)
                return rc;
            offset += name.Length;
        }
        return ResultCode.OK;
    }

    private static Pager PagerOf(BTree btree)
        => btree.Bt?.Pager ?? throw new InvalidOperationException("The database is not open.");
}
