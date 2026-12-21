using System.Runtime.CompilerServices;
using SatsaviDB.Storage.Concurrency;
using Xunit;

namespace SatsaviDB.Tests;

public sealed class WriterAdmissionQueueTests
{
    [Fact]
    public async Task WaitingWritersAreAdmittedInTicketOrder()
    {
        var queue = new WriterAdmissionQueue();
        long owner = queue.Acquire(0);
        long first = -1;
        long second = -1;
        try
        {
            Task<long> firstWaiter = Task.Run(() => queue.Acquire(5_000));
            Assert.True(SpinWait.SpinUntil(
                () => queue.Metrics().WaitingWriters == 1,
                TimeSpan.FromSeconds(2)));

            Task<long> secondWaiter = Task.Run(() => queue.Acquire(5_000));
            Assert.True(SpinWait.SpinUntil(
                () => queue.Metrics().WaitingWriters == 2,
                TimeSpan.FromSeconds(2)));

            queue.Release(owner);
            owner = -1;
            first = await firstWaiter.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(1, first);
            Assert.False(secondWaiter.IsCompleted);

            queue.Release(first);
            first = -1;
            second = await secondWaiter.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(2, second);
        }
        finally
        {
            if (owner >= 0) queue.Release(owner);
            if (first >= 0) queue.Release(first);
            if (second >= 0) queue.Release(second);
        }

        WriterQueueMetrics metrics = queue.Metrics();
        Assert.Equal(0, metrics.WaitingWriters);
        Assert.Equal(2, metrics.PeakWaitingWriters);
        Assert.Equal(3, metrics.Admissions);
    }

    [Fact]
    public async Task WaiterWhoseConditionHoldsWhenItsTurnComesIsNotAdmitted()
    {
        var queue = new WriterAdmissionQueue();
        long owner = queue.Acquire(0);
        var promoted = new StrongBox<bool>(false);
        long successor = -1;
        try
        {
            Task<(bool Admitted, long Ticket)> waiter = Task.Run(() =>
            {
                bool admitted = queue.TryAcquireUnless(promoted,
                    static state => Volatile.Read(ref state.Value), 60_000, out long ticket);
                return (admitted, ticket);
            });
            Assert.True(SpinWait.SpinUntil(
                () => queue.Metrics().WaitingWriters == 1,
                TimeSpan.FromSeconds(2)));

            Volatile.Write(ref promoted.Value, true);
            queue.Release(owner);
            owner = -1;
            (bool admitted, long ticket) = await waiter.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(admitted);
            Assert.Equal(-1, ticket);

            successor = queue.Acquire(0);
            Assert.Equal(2, successor);
        }
        finally
        {
            if (owner >= 0) queue.Release(owner);
            if (successor >= 0) queue.Release(successor);
        }

        WriterQueueMetrics metrics = queue.Metrics();
        Assert.Equal(0, metrics.WaitingWriters);
        Assert.Equal(2, metrics.Admissions);
    }

    [Fact]
    public async Task TimedOutTicketDoesNotBlockTheNextWriter()
    {
        var queue = new WriterAdmissionQueue();
        long owner = queue.Acquire(0);
        long successor = -1;
        try
        {
            SatsaviException timeout = await Assert.ThrowsAsync<SatsaviException>(
                () => Task.Run(() => queue.Acquire(20)));
            Assert.Equal((int)ResultCode.Busy, timeout.SatsaviErrorCode);

            Task<long> nextWaiter = Task.Run(() => queue.Acquire(2_000));
            Assert.True(SpinWait.SpinUntil(
                () => queue.Metrics().WaitingWriters == 1,
                TimeSpan.FromSeconds(2)));

            queue.Release(owner);
            owner = -1;
            successor = await nextWaiter.WaitAsync(TimeSpan.FromSeconds(2));
            Assert.Equal(2, successor);
        }
        finally
        {
            if (owner >= 0) queue.Release(owner);
            if (successor >= 0) queue.Release(successor);
        }

        WriterQueueMetrics metrics = queue.Metrics();
        Assert.Equal(0, metrics.WaitingWriters);
        Assert.Equal(2, metrics.Admissions);
    }
}
