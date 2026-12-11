using SatsaviDB.IO;
using SatsaviDB.Infrastructure.Threading;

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
    /// Gets or sets the estimated in-memory sort bytes at which rows spill to
    /// temporary storage. The default is 4 MiB; zero disables threshold-based
    /// spilling.
    /// </summary>
    public long ExternalSortThreshold { get; set; } = DefaultExternalSortThreshold;
    /// <summary>
    /// Gets or sets top kheap max size.
    /// </summary>
    public int TopKHeapMaxSize { get; set; } = 20_000;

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
            ExternalSortThreshold = DefaultExternalSortThreshold;
            TopKHeapMaxSize = 20_000;
            _initialized = false;
        }
    }
}
