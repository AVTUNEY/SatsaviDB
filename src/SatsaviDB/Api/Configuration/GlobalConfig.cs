using SatsaviDB.IO;
using SatsaviDB.Infrastructure.Threading;
using SatsaviDB.Infrastructure;
using SatsaviDB.Infrastructure.Statistics;

namespace SatsaviDB;

/// <summary>
/// Provides process-wide defaults and callbacks used by SatsaviDB.
/// </summary>
/// <remarks>
/// Configure global values before opening connections. Per-connection resource
/// limits and cache settings should be preferred when isolation is required.
/// Mutating this object concurrently with initialization or active operations is
/// not supported.
/// </remarks>
public sealed class GlobalConfig
{
    private const long DefaultExternalSortThreshold = 4 * 1024 * 1024;

    private static readonly GlobalConfig _instance = new();
    /// <summary>
    /// Gets the process-wide configuration instance.
    /// </summary>
    public static GlobalConfig Instance => _instance;

    internal StatisticsRegistry Statistics { get; } = new();

    private GlobalConfig() { }

    /// <summary>
    /// Gets or sets thread safe.
    /// </summary>
    public int ThreadSafe { get; set; } = 2;

    /// <summary>
    /// Gets or sets memory limit.
    /// </summary>
    public long MemoryLimit { get; set; } = 0;

    /// <summary>
    /// Gets or sets heap alarm threshold.
    /// </summary>
    public long HeapAlarmThreshold { get; set; } = long.MaxValue;

    /// <summary>
    /// Gets or sets heap alarm callback.
    /// </summary>
    public Action<long>? HeapAlarmCallback { get; set; }

    /// <summary>
    /// Gets or sets page cache size.
    /// </summary>
    public int PageCacheSize { get; set; } = 0;

    /// <summary>
    /// Gets or sets page cache slot size.
    /// </summary>
    public int PageCacheSlotSize { get; set; } = SatsaviLimits.DefaultPageSize + 8;

    /// <summary>
    /// Gets or sets lookaside size.
    /// </summary>
    public int LookasideSize { get; set; } = SatsaviLimits.DefaultLookasideSize;
    /// <summary>
    /// Gets or sets lookaside slots.
    /// </summary>
    public int LookasideSlots { get; set; } = SatsaviLimits.DefaultLookasideSlots;

    /// <summary>
    /// Gets or sets default mmap size.
    /// </summary>
    public long DefaultMmapSize { get; set; } = SatsaviLimits.DefaultMmapSize;

    /// <summary>
    /// Gets or sets max mmap size.
    /// </summary>
    public long MaxMmapSize { get; set; } = SatsaviLimits.MaxMmapSize;

    /// <summary>
    /// Gets or sets log callback.
    /// </summary>
    public Action<int, string>? LogCallback { get; set; }

    /// <summary>
    /// Gets or sets wal auto checkpoint.
    /// </summary>
    public int WalAutoCheckpoint { get; set; } = SatsaviLimits.DefaultWalAutoCheckpoint;

    /// <summary>
    /// Gets or sets the estimated in-memory sort bytes at which rows spill to
    /// temporary storage. The default is 4 MiB; zero disables threshold-based
    /// spilling.
    /// </summary>
    public long ExternalSortThreshold { get; set; } = DefaultExternalSortThreshold;
    /// <summary>
    /// Gets or sets top kheap max size.
    /// </summary>
    public int TopKHeapMaxSize { get; set; } = 20_000;
    /// <summary>
    /// Gets or sets adaptive memory thresholds.
    /// </summary>
    public bool AdaptiveMemoryThresholds { get; set; } = true;

    /// <summary>
    /// Gets or sets enable index seek batching.
    /// </summary>
    public bool EnableIndexSeekBatching { get; set; } = true;
    /// <summary>
    /// Gets or sets index seek buffer size.
    /// </summary>
    public int IndexSeekBufferSize { get; set; } = 64;

    internal QueryPlanCache QueryPlanCache { get; } = new QueryPlanCache(256);
    /// <summary>
    /// Gets or sets enable query plan cache.
    /// </summary>
    public bool EnableQueryPlanCache { get; set; } = true;

    internal ResultSetCache ResultSetCache { get; } = new ResultSetCache(128);
    /// <summary>
    /// Gets or sets enable result cache.
    /// </summary>
    public bool EnableResultCache { get; set; } = true;

    private volatile bool _initialized;
    private readonly object _initLock = new();

    /// <summary>
    /// Gets is initialized.
    /// </summary>
    public bool IsInitialized => _initialized;

    /// <summary>
    /// Initializes the component.
    /// </summary>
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

    /// <summary>
    /// Restores the default state.
    /// </summary>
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
            ExternalSortThreshold = DefaultExternalSortThreshold;
            TopKHeapMaxSize = 20_000;
            AdaptiveMemoryThresholds = true;
            EnableIndexSeekBatching = true;
            IndexSeekBufferSize = 64;
            EnableQueryPlanCache = true;
            EnableResultCache = true;
            QueryPlanCache.Clear();
            ResultSetCache.Clear();
            LogCallback = null;
            Statistics.Clear();
            _initialized = false;
        }
    }

    /// <summary>
    /// Performs the log operation.
    /// </summary>
    public void Log(int errCode, string message) => LogCallback?.Invoke(errCode, message);
    /// <summary>
    /// Performs the log operation.
    /// </summary>
    public void Log(ResultCode rc, string message) => Log((int)rc, message);
}

