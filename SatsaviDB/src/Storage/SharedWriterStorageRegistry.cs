using System.Collections.Concurrent;
using SatsaviDB.IO;

namespace SatsaviDB.Storage;

internal static class SharedWriterStorageRegistry
{
    internal sealed class Entry
    {
        internal readonly object Gate = new();
        internal BTree? Owner;
        internal BTree? LastWriter;
        internal int References;
    }

    private static readonly ConcurrentDictionary<string, Entry> Entries =
        new(StringComparer.OrdinalIgnoreCase);
    private static readonly object RegistryGate = new();

    private static string Normalize(string path) => Path.GetFullPath(path);

    internal static void Register(string path)
    {
        lock (RegistryGate)
        {
            var entry = Entries.GetOrAdd(Normalize(path), static _ => new Entry());
            lock (entry.Gate) entry.References++;
        }
    }

    internal static void Release(string path)
    {
        string key = Normalize(path);
        BTree? close = null;
        lock (RegistryGate)
        {
            if (!Entries.TryGetValue(key, out var entry)) return;
            lock (entry.Gate)
            {
                if (entry.References > 0) entry.References--;
                if (entry.References == 0 && Entries.TryRemove(
                    new KeyValuePair<string, Entry>(key, entry)))
                {
                    close = entry.Owner;
                    entry.Owner = null;
                }
            }
        }
        close?.Close();
    }

    internal static void SimulateCrashClose(string path)
    {
        if (!Entries.TryGetValue(Normalize(path), out var entry)) return;
        BTree? crashed;
        lock (entry.Gate)
        {
            // Remove the owner before crash-closing it so Release cannot later
            // perform normal journal cleanup through BTree.Close.
            crashed = entry.Owner;
            entry.Owner = null;
        }
        crashed?.SimulateCrashCloseForTests();
    }

    internal static Attachment Attach(string path, IVirtualFileSystem vfs, BTree connectionTree)
    {
        var entry = Entries.GetOrAdd(Normalize(path), static _ => new Entry());
        lock (entry.Gate)
        {
            bool externalWalAdvance = false;
            if (entry.Owner == null)
            {
                var rc = BTree.Open(vfs, path, db: null, out var owner, flags: 0,
                    vfsFlags: (int)(OpenFlags.ReadWrite | OpenFlags.Create));
                if (rc != ResultCode.OK || owner?.Bt == null)
                    throw new SatsaviException("cannot open shared writer storage", rc);
                owner.Bt.Pager?.SetBusyTimeout(1000);
                rc = owner.Bt.Pager?.SharedLock() ?? ResultCode.OK;
                if (rc != ResultCode.OK)
                {
                    owner.Close();
                    throw new SatsaviException($"cannot lock shared writer storage ({rc})", rc);
                }
                entry.Owner = owner;
            }
            else if (entry.Owner.WalSnapshotSequence != 0)
            {
                externalWalAdvance = entry.Owner.WalPublishedSequence !=
                    entry.Owner.WalSnapshotSequence;
                if (externalWalAdvance)
                {
                    var refreshRc = entry.Owner.RefreshReadSnapshot(forceCacheReload: true);
                    if (refreshRc != ResultCode.OK)
                        throw new SatsaviException("cannot refresh shared writer storage", refreshRc);
                }
            }

            bool requiresLogicalRebase = externalWalAdvance ||
                !ReferenceEquals(entry.LastWriter, connectionTree);
            entry.LastWriter = connectionTree;
            var original = connectionTree.Bt;
            connectionTree.Bt = entry.Owner.Bt;
            return new Attachment(connectionTree, original, entry, requiresLogicalRebase);
        }
    }

    internal sealed class Attachment(
        BTree tree,
        BtShared? original,
        Entry entry,
        bool requiresLogicalRebase) : IDisposable
    {
        private int _disposed;
        internal bool RequiresLogicalRebase { get; } = requiresLogicalRebase;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            lock (entry.Gate)
            {
                tree.TripAllCursors((int)ResultCode.Abort, writeOnly: false);
                tree.Bt = original;
                if (original != null)
                    tree.RefreshReadSnapshot(forceCacheReload: true);
            }
        }
    }
}
