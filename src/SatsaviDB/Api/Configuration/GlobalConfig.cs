using SatsaviDB.IO;
using SatsaviDB.Infrastructure.Threading;

namespace SatsaviDB;

public sealed class GlobalConfig
{
    private const long DefaultExternalSortThreshold = 4 * 1024 * 1024;

    private static readonly GlobalConfig _instance = new();
    public static GlobalConfig Instance => _instance;

    private GlobalConfig() { }

    public int ThreadSafe { get; set; } = 2;

    public long MemoryLimit { get; set; } = 0;

    public long ExternalSortThreshold { get; set; } = DefaultExternalSortThreshold;
    public int TopKHeapMaxSize { get; set; } = 20_000;

    private volatile bool _initialized;
    private readonly object _initLock = new();

    public bool IsInitialized => _initialized;

    public void Initialize()
    {
        if (_initialized) return;
        lock (_initLock)
        {
            if (_initialized) return;
            MutexFactory.IsMultiThreaded = ThreadSafe > 0;
            VfsRegistry.RegisterBuiltins();
            _initialized = true;
        }
    }

    public void Reset()
    {
        lock (_initLock)
        {
            ThreadSafe = 2;
            MemoryLimit = 0;
            ExternalSortThreshold = DefaultExternalSortThreshold;
            TopKHeapMaxSize = 20_000;
            _initialized = false;
        }
    }
}
