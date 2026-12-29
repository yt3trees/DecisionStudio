using Decision.Desktop;
using Xunit;

namespace Decision.Tests;

public sealed class DesktopShutdownTests
{
    [Fact]
    public async Task RunAsync_RunsStopThenDisposeOnce_AndJoinsConcurrentCallers()
    {
        var shutdown = new AppShutdown();
        var events = new List<string>();
        var stopGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var stopCalls = 0;
        var disposeCalls = 0;

        Task Stop(CancellationToken ct)
        {
            Interlocked.Increment(ref stopCalls);
            lock (events) events.Add("stop-start");
            return stopGate.Task.ContinueWith(_ => { lock (events) events.Add("stop-end"); }, ct);
        }

        ValueTask Dispose()
        {
            Interlocked.Increment(ref disposeCalls);
            lock (events) events.Add("dispose");
            return ValueTask.CompletedTask;
        }

        var first = shutdown.RunAsync(Stop, Dispose);
        var second = shutdown.RunAsync(Stop, Dispose);
        Assert.Same(first, second);
        Assert.Same(first, shutdown.CurrentOrCompleted);
        Assert.True(shutdown.IsRunning);
        Assert.False(shutdown.IsCompleted);

        stopGate.SetResult();
        await first;

        Assert.False(shutdown.IsRunning);
        Assert.True(shutdown.IsCompleted);
        Assert.Equal(1, stopCalls);
        Assert.Equal(1, disposeCalls);
        Assert.Equal(["stop-start", "stop-end", "dispose"], events);
    }

    [Fact]
    public async Task RunAsync_StillDisposesWhenStopTimesOutOrThrows()
    {
        var shutdown = new AppShutdown();
        var disposed = false;

        await shutdown.RunAsync(
            async ct => await Task.Delay(TimeSpan.FromSeconds(10), ct),
            () =>
            {
                disposed = true;
                return ValueTask.CompletedTask;
            },
            stopTimeout: TimeSpan.FromMilliseconds(50),
            disposeTimeout: TimeSpan.FromSeconds(1));

        Assert.True(disposed);
        Assert.True(shutdown.IsCompleted);
    }

    [Fact]
    public async Task RunAsync_BoundsHangingDispose()
    {
        var shutdown = new AppShutdown();
        var never = new TaskCompletionSource();

        var sw = System.Diagnostics.Stopwatch.StartNew();
        await shutdown.RunAsync(
            _ => Task.CompletedTask,
            () => new ValueTask(never.Task),
            stopTimeout: TimeSpan.FromSeconds(1),
            disposeTimeout: TimeSpan.FromMilliseconds(60));
        sw.Stop();

        Assert.True(shutdown.IsCompleted);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public void MainForm_OnFormClosing_IsSynchronousAndProgramWaitsForShutdown()
    {
        var repo = FindRepoRoot();
        var mainForm = File.ReadAllText(Path.Combine(repo, "src", "Decision.Desktop", "MainForm.cs"));
        var program = File.ReadAllText(Path.Combine(repo, "src", "Decision.Desktop", "Program.cs"));

        Assert.DoesNotContain("async void OnFormClosing", mainForm);
        Assert.Contains("protected override void OnFormClosing(FormClosingEventArgs e)", mainForm);
        Assert.Contains("ShutdownAndCloseAsync()", mainForm);
        Assert.Contains("form.WaitForShutdown();", program);
    }

    private static string FindRepoRoot()
    {
        foreach (var start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "DecisionStudio.slnx")))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        throw new InvalidOperationException("Repository root not found.");
    }
}
