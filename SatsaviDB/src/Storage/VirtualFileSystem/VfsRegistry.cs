using SatsaviDB.Infrastructure.Threading;

namespace SatsaviDB.IO;

public static class VfsRegistry
{
    private static readonly List<IVirtualFileSystem> _list = new();
    private static readonly SatsaviMutex _mutex = MutexFactory.CreateRecursive();

    public static void Register(IVirtualFileSystem vfs, bool makeDefault = false)
    {
        ArgumentNullException.ThrowIfNull(vfs);
        using var _ = _mutex.Lock();

        int existing = _list.FindIndex(v =>
            string.Equals(v.Name, vfs.Name, StringComparison.Ordinal));
        if (existing >= 0) _list.RemoveAt(existing);

        if (makeDefault)
            _list.Insert(0, vfs);
        else
            _list.Add(vfs);
    }

    public static void Unregister(string name)
    {
        using var _ = _mutex.Lock();
        int idx = _list.FindIndex(v =>
            string.Equals(v.Name, name, StringComparison.Ordinal));
        if (idx >= 0) _list.RemoveAt(idx);
    }

    public static IVirtualFileSystem? Find(string? name = null)
    {
        using var _ = _mutex.Lock();
        if (_list.Count == 0) return null;
        if (string.IsNullOrEmpty(name)) return _list[0];
        return _list.Find(v =>
            string.Equals(v.Name, name, StringComparison.Ordinal));
    }

    public static string[] Names()
    {
        using var _ = _mutex.Lock();
        return _list.Select(v => v.Name).ToArray();
    }

    public static void RegisterBuiltins()
    {
        Register(new DefaultVfs(), makeDefault: true);
        Register(MemoryVfs.Instance, makeDefault: false);
    }
}

