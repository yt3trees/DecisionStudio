using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Decision.Tests;

public sealed class PipelineSchedulerTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "decision-scheduler-tests-" + Guid.NewGuid().ToString("N"));
    private readonly PipelineStore _store;
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public PipelineSchedulerTests()
    {
        _store = new PipelineStore(_dir);
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { /* best effort */ }
    }

    private void Save(string key, bool enabled, int interval) =>
        _store.SavePipeline(key, new PipelineDefinition
        {
            Schedule = new PipelineScheduleConfig { Enabled = enabled, IntervalMinutes = interval, Mode = "mock" }
        });

    private PipelineSchedulerService Create(Func<PipelineRunRequest, CancellationToken, Task> run) =>
        new(_store, run, () => _now, NullLogger<PipelineSchedulerService>.Instance);

    [Fact]
    public async Task ReEnablingAfterAWhileStartsAFreshIntervalInsteadOfFiringImmediately()
    {
        var runs = new List<string>();
        var svc = Create((req, _) => { lock (runs) runs.Add(req.PipelineKey!); return Task.CompletedTask; });
        Save("job", true, 10);
        svc.CheckAndStartDuePipelines(default); // baseline
        Save("job", false, 10);
        _now += TimeSpan.FromHours(5);
        svc.CheckAndStartDuePipelines(default); // seen disabled: baseline forgotten
        Save("job", true, 10);
        _now += TimeSpan.FromMinutes(1);
        svc.CheckAndStartDuePipelines(default); // fresh baseline, must not run
        await svc.WaitForRunsAsync();
        Assert.Empty(runs);

        _now += TimeSpan.FromMinutes(10);
        svc.CheckAndStartDuePipelines(default);
        await svc.WaitForRunsAsync();
        Assert.Equal(["job"], runs);
    }

    [Fact]
    public async Task ShorteningTheIntervalStartsAFreshBaseline()
    {
        var runs = 0;
        var svc = Create((_, _) => { Interlocked.Increment(ref runs); return Task.CompletedTask; });
        Save("job", true, 120);
        svc.CheckAndStartDuePipelines(default);
        _now += TimeSpan.FromMinutes(60);
        Save("job", true, 5); // would be "overdue" against the old baseline
        svc.CheckAndStartDuePipelines(default);
        await svc.WaitForRunsAsync();
        Assert.Equal(0, runs);
        _now += TimeSpan.FromMinutes(5);
        svc.CheckAndStartDuePipelines(default);
        await svc.WaitForRunsAsync();
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task SlowPipelineDoesNotBlockOthersAndIsNeverRunConcurrentlyWithItself()
    {
        var slowGate = new TaskCompletionSource();
        var started = new List<string>();
        var svc = Create(async (req, _) =>
        {
            lock (started) started.Add(req.PipelineKey!);
            if (req.PipelineKey == "slow") await slowGate.Task;
        });
        Save("slow", true, 1);
        Save("fast", true, 1);
        svc.CheckAndStartDuePipelines(default); // baselines
        _now += TimeSpan.FromMinutes(1);
        svc.CheckAndStartDuePipelines(default);
        await WaitUntilAsync(() => { lock (started) return started.Contains("fast") && started.Contains("slow"); });

        _now += TimeSpan.FromMinutes(1);
        svc.CheckAndStartDuePipelines(default); // slow still running: skipped; fast runs again
        await WaitUntilAsync(() => { lock (started) return started.Count(k => k == "fast") == 2; });
        lock (started) Assert.Single(started, k => k == "slow");

        slowGate.SetResult();
        await svc.WaitForRunsAsync();
        _now += TimeSpan.FromMinutes(1);
        svc.CheckAndStartDuePipelines(default);
        await svc.WaitForRunsAsync();
        lock (started) Assert.Equal(2, started.Count(k => k == "slow"));
    }

    [Fact]
    public async Task FailingRunDoesNotStopLaterRuns()
    {
        var runs = 0;
        var svc = Create((_, _) => { Interlocked.Increment(ref runs); throw new InvalidOperationException("boom"); });
        Save("job", true, 1);
        svc.CheckAndStartDuePipelines(default);
        _now += TimeSpan.FromMinutes(1);
        svc.CheckAndStartDuePipelines(default);
        await svc.WaitForRunsAsync();
        _now += TimeSpan.FromMinutes(1);
        svc.CheckAndStartDuePipelines(default);
        await svc.WaitForRunsAsync();
        Assert.Equal(2, runs);
    }

    [Fact]
    public async Task CorruptPipelineFileDoesNotStopOtherScheduledPipelines()
    {
        var runs = new List<string>();
        var svc = Create((req, _) => { lock (runs) runs.Add(req.PipelineKey!); return Task.CompletedTask; });
        Save("healthy", true, 1);
        File.WriteAllText(Path.Combine(_dir, "corrupt.pipeline.json"), "{ broken");

        svc.CheckAndStartDuePipelines(default); // baseline
        _now += TimeSpan.FromMinutes(1);
        svc.CheckAndStartDuePipelines(default);
        await svc.WaitForRunsAsync();

        Assert.Equal(["healthy"], runs);
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("Condition not reached.");
            await Task.Delay(10);
        }
    }
}
