namespace SatsaviDB.Infrastructure.Threading;

internal abstract class SatsaviMutex : IDisposable
{
    private bool _disposed;

    public abstract void Enter();
    public abstract bool TryEnter();
    public abstract void Leave();

    public MutexScope Lock()
    {
        Enter();
        return new MutexScope(this);
    }

    protected virtual void Dispose(bool disposing) { }

    public void Dispose()
    {
        if (!_disposed)
        {
            _disposed = true;
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }
    }

    public readonly struct MutexScope : IDisposable
    {
        private readonly SatsaviMutex _mutex;
        internal MutexScope(SatsaviMutex m) => _mutex = m;
        public void Dispose() => _mutex.Leave();
    }
}

internal sealed class NoMutex : SatsaviMutex
{
    public static readonly NoMutex Instance = new();
    public override void Enter() { }
    public override bool TryEnter() => true;
    public override void Leave() { }
}

internal sealed class ObjectMutex : SatsaviMutex
{
    private readonly object _gate = new();

    public override void Enter() => Monitor.Enter(_gate);
    public override bool TryEnter() => Monitor.TryEnter(_gate);
    public override void Leave() => Monitor.Exit(_gate);
}

internal sealed class SlimMutex : SatsaviMutex
{
    private readonly SemaphoreSlim _sem = new(1, 1);

    public override void Enter() => _sem.Wait();
    public override bool TryEnter() => _sem.Wait(0);
    public override void Leave() => _sem.Release();

    protected override void Dispose(bool disposing)
    {
        if (disposing) _sem.Dispose();
    }
}

internal static class MutexFactory
{
    private static volatile bool _isMultiThreaded = true;

    public static bool IsMultiThreaded
    {
        get => _isMultiThreaded;
        set => _isMultiThreaded = value;
    }

    public static SatsaviMutex CreateFast() => _isMultiThreaded ? new SlimMutex() : NoMutex.Instance;
    public static SatsaviMutex CreateRecursive() => _isMultiThreaded ? new ObjectMutex() : NoMutex.Instance;
    public static SatsaviMutex CreateStatic() => CreateRecursive();
}

