using System.Collections.Concurrent;
using Launcher.App.Perforce;

namespace Launcher.App.Tests.Perforce;

public sealed class PerforceLaunchQueueTests
{
    [Fact]
    public async Task EnqueueAsync_executes_operations_in_fifo_order_without_overlap()
    {
        var queue = new PerforceLaunchQueue();
        var firstStarted = NewSignal();
        var releaseFirst = NewSignal();
        var secondStarted = NewSignal();
        var order = new ConcurrentQueue<string>();
        var activeOperations = 0;
        var maximumActiveOperations = 0;

        var first = queue.EnqueueAsync(async cancellationToken =>
        {
            var active = Interlocked.Increment(ref activeOperations);
            UpdateMaximum(ref maximumActiveOperations, active);
            order.Enqueue("first-started");
            firstStarted.TrySetResult(true);
            await releaseFirst.Task.WaitAsync(cancellationToken);
            order.Enqueue("first-finished");
            Interlocked.Decrement(ref activeOperations);
            return 1;
        }, CancellationToken.None);

        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = queue.EnqueueAsync(cancellationToken =>
        {
            var active = Interlocked.Increment(ref activeOperations);
            UpdateMaximum(ref maximumActiveOperations, active);
            order.Enqueue("second-started");
            secondStarted.TrySetResult(true);
            Interlocked.Decrement(ref activeOperations);
            return Task.FromResult(2);
        }, CancellationToken.None);

        try
        {
            Assert.False(secondStarted.Task.IsCompleted);
        }
        finally
        {
            releaseFirst.TrySetResult(true);
        }

        Assert.Equal(1, await first.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(2, await second.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Equal(["first-started", "first-finished", "second-started"], order.ToArray());
        Assert.Equal(1, maximumActiveOperations);
    }

    [Fact]
    public async Task EnqueueAsync_runs_later_operations_after_an_operation_fails()
    {
        var queue = new PerforceLaunchQueue();
        var firstStarted = NewSignal();
        var failFirst = NewSignal();
        var expectedException = new InvalidOperationException("synthetic failure");
        var first = queue.EnqueueAsync<int>(async _ =>
        {
            firstStarted.TrySetResult(true);
            await failFirst.Task;
            throw expectedException;
        }, CancellationToken.None);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var second = queue.EnqueueAsync(
            _ => Task.FromResult(42),
            CancellationToken.None);
        failFirst.TrySetResult(true);

        var actualException = await Assert.ThrowsAsync<InvalidOperationException>(() => first);

        Assert.Same(expectedException, actualException);
        Assert.Equal(42, await second.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task EnqueueAsync_skips_a_cancelled_waiting_operation_and_runs_later_operations()
    {
        var queue = new PerforceLaunchQueue();
        var firstStarted = NewSignal();
        var releaseFirst = NewSignal();
        var cancelledOperationStarted = false;

        var first = queue.EnqueueAsync(async cancellationToken =>
        {
            firstStarted.TrySetResult(true);
            await releaseFirst.Task.WaitAsync(cancellationToken);
            return 1;
        }, CancellationToken.None);
        await firstStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        using var cancellation = new CancellationTokenSource();
        var cancelled = queue.EnqueueAsync<int>(_ =>
        {
            cancelledOperationStarted = true;
            return Task.FromResult(2);
        }, cancellation.Token);
        cancellation.Cancel();
        var later = queue.EnqueueAsync(_ => Task.FromResult(3), CancellationToken.None);

        releaseFirst.TrySetResult(true);

        Assert.Equal(1, await first.WaitAsync(TimeSpan.FromSeconds(5)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => cancelled);
        Assert.False(cancelledOperationStarted);
        Assert.Equal(3, await later.WaitAsync(TimeSpan.FromSeconds(5)));
    }

    private static TaskCompletionSource<bool> NewSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    private static void UpdateMaximum(ref int maximum, int value)
    {
        var current = Volatile.Read(ref maximum);
        while (value > current)
        {
            var observed = Interlocked.CompareExchange(ref maximum, value, current);
            if (observed == current)
                return;

            current = observed;
        }
    }
}
