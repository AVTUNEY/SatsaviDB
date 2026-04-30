using SatsaviDB.IO;
using SatsaviDB.Threading;
using SatsaviDB.Utils;
using SatsaviDB.Utils.Common;

namespace SatsaviDB;

public sealed class GlobalConfig
{

    private static readonly GlobalConfig _instance = new();
    public static GlobalConfig Instance => _instance;

    private GlobalConfig() { }

    public int ThreadSafe { get; set; } = 2;

    public long MemoryLimit { get; set; } = 0;

    public long HeapAlarmThreshold { get; set; } = long.MaxValue;

    public Action<long>? HeapAlarmCallback { get; set; }

    public int PageCacheSize { get; set; } = 0;

    public int PageCacheSlotSize { get; set; } = SatsaviLimits.DefaultPageSize + 8;

    public int LookasideSize { get; set; } = SatsaviLimits.DefaultLookasideSize;
    public int LookasideSlots { get; set; } = SatsaviLimits.DefaultLookasideSlots;

    public long DefaultMmapSize { get; set; } = SatsaviLimits.DefaultMmapSize;

    public long MaxMmapSize { get; set; } = SatsaviLimits.MaxMmapSize;

    public Action<int, string>? LogCallback { get; set; }

    public int WalAutoCheckpoint { get; set; } = SatsaviLimits.DefaultWalAutoCheckpoint;

    public SatsaviRandom Prng { get; } = SatsaviRandom.Instance;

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
            HeapAlarmThreshold = long.MaxValue;
            HeapAlarmCallback = null;
            PageCacheSize = 0;
            PageCacheSlotSize = SatsaviLimits.DefaultPageSize + 8;
            LookasideSize = SatsaviLimits.DefaultLookasideSize;
            LookasideSlots = SatsaviLimits.DefaultLookasideSlots;
            DefaultMmapSize = SatsaviLimits.DefaultMmapSize;
            MaxMmapSize = SatsaviLimits.MaxMmapSize;
            WalAutoCheckpoint = SatsaviLimits.DefaultWalAutoCheckpoint;
            LogCallback = null;
            _initialized = false;
        }
    }

    public void Log(int errCode, string message) => LogCallback?.Invoke(errCode, message);
    public void Log(ResultCode rc, string message) => Log((int)rc, message);
}

