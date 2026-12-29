namespace Decision.Desktop;

/// <summary>
/// Runs web host stop and disposal at most once on a background thread so closing the main window can defer
/// until cleanup finishes, and Program.Main can wait for cleanup on non-interactive exits (such as OS shutdown).
/// </summary>
internal sealed class AppShutdown
{
    private readonly object _gate = new();
    private Task? _task;

    public bool IsRunning
    {
        get
        {
            lock (_gate) return _task is { IsCompleted: false };
        }
    }

    public bool IsCompleted
    {
        get
        {
            lock (_gate) return _task is { IsCompleted: true };
        }
    }

    public Task CurrentOrCompleted
    {
        get
        {
            lock (_gate) return _task ?? Task.CompletedTask;
        }
    }

    /// <summary>Starts (or joins) stopping and disposing the host once. Never throws.</summary>
    public Task RunAsync(
        Func<CancellationToken, Task> stopAsync,
        Func<ValueTask> disposeAsync,
        TimeSpan? stopTimeout = null,
        TimeSpan? disposeTimeout = null)
    {
        lock (_gate)
        {
            _task ??= Task.Run(() => ExecuteAsync(
                stopAsync,
                disposeAsync,
                stopTimeout ?? TimeSpan.FromSeconds(3),
                disposeTimeout ?? TimeSpan.FromSeconds(3)));
            return _task;
        }
    }

    private static async Task ExecuteAsync(
        Func<CancellationToken, Task> stopAsync,
        Func<ValueTask> disposeAsync,
        TimeSpan stopTimeout,
        TimeSpan disposeTimeout)
    {
        try
        {
            using var cts = new CancellationTokenSource(stopTimeout);
            await stopAsync(cts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Shutting down; still dispose the host below.
        }

        try
        {
            var disposeTask = disposeAsync().AsTask();
            await Task.WhenAny(disposeTask, Task.Delay(disposeTimeout)).ConfigureAwait(false);
        }
        catch
        {
            // Shutting down; nothing more to do.
        }
    }
}
