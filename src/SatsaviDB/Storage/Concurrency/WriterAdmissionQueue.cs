namespace SatsaviDB.Storage.Concurrency;

internal sealed class WriterAdmissionQueue
{
    private readonly object _gate = new();
    private readonly HashSet<long> _abandoned = new();
    private long _nextTicket;
    private long _servingTicket;
    private int _waitingWriters;
    private int _peakWaitingWriters;
    private long _admissions;
    private long _waitTicks;

    internal long Acquire(int timeoutMilliseconds)
    {
        lock (_gate)
        {
            long ticket = _nextTicket++;
            if (ticket == _servingTicket)
            {
                _admissions++;
                return ticket;
            }

            long waitStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            _waitingWriters++;
            _peakWaitingWriters = Math.Max(_peakWaitingWriters, _waitingWriters);
            while (ticket != _servingTicket)
            {
                int waitMilliseconds;
                if (timeoutMilliseconds < 0)
                {
                    waitMilliseconds = Timeout.Infinite;
                }
                else
                {
                    int elapsed = (int)ElapsedMilliseconds(waitStarted);
                    waitMilliseconds = timeoutMilliseconds - elapsed;
                    if (waitMilliseconds <= 0)
                    {
                        _waitingWriters--;
                        _waitTicks += ElapsedTicks(waitStarted);
                        Abandon(ticket);
                        throw new SatsaviException(
                            "another connection owns this database's writer role",
                            ResultCode.Busy);
                    }
                }

                Monitor.Wait(_gate, waitMilliseconds);
            }
            _waitingWriters--;
            _admissions++;
            _waitTicks += ElapsedTicks(waitStarted);
            return ticket;
        }
    }

    internal void Release(long ticket)
    {
        lock (_gate)
        {
            if (ticket != _servingTicket) return;
            _servingTicket++;
            AdvancePastAbandoned();
            Monitor.PulseAll(_gate);
        }
    }

    internal WriterQueueMetrics Metrics()
    {
        lock (_gate)
        {
            long waitMicroseconds = (long)(_waitTicks * 1_000_000d /
                System.Diagnostics.Stopwatch.Frequency);
            return new WriterQueueMetrics(
                _waitingWriters,
                _peakWaitingWriters,
                _admissions,
                waitMicroseconds / 1000,
                waitMicroseconds);
        }
    }

    private void Abandon(long ticket)
    {
        _abandoned.Add(ticket);
        AdvancePastAbandoned();
        Monitor.PulseAll(_gate);
    }

    private void AdvancePastAbandoned()
    {
        while (_abandoned.Remove(_servingTicket))
            _servingTicket++;
    }

    private static long ElapsedMilliseconds(long startedTimestamp)
        => (long)System.Diagnostics.Stopwatch
            .GetElapsedTime(startedTimestamp).TotalMilliseconds;

    private static long ElapsedTicks(long startedTimestamp)
        => System.Diagnostics.Stopwatch.GetTimestamp() - startedTimestamp;
}

internal readonly record struct WriterQueueMetrics(
    int WaitingWriters,
    int PeakWaitingWriters,
    long Admissions,
    long WaitMilliseconds,
    long WaitMicroseconds);
