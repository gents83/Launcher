namespace Launcher.App.Perforce;

public sealed class PerforceLaunchQueue
{
    private readonly object _gate = new();
    private Task _tail = Task.CompletedTask;

    public Task<T> EnqueueAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(operation);

        Task predecessor;
        var release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            predecessor = _tail;
            _tail = release.Task;
        }

        return ExecuteAsync(predecessor, release, operation, cancellationToken);
    }

    private static async Task<T> ExecuteAsync<T>(
        Task predecessor,
        TaskCompletionSource<bool> release,
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken)
    {
        try
        {
            await predecessor.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            return await operation(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            release.TrySetResult(true);
        }
    }
}
