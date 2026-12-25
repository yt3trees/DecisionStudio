using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Web;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Decision.Tests;

/// <summary>Built-in scheduler edge cases: baselines, request contents and shutdown.</summary>
public sealed class PipelineSchedulerEdgeTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "decision-scheduler-edge-" + Guid.NewGuid().ToString("N"));
    private readonly PipelineStore _store;
    private DateTimeOffset _now = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);

    public PipelineSchedulerEdgeTests() => _store = new PipelineStore(_dir);

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch { }
    }

    private void Save(string key, bool enabled, int interval, string mode = "mock", bool scripts = false) =>
        _store.SavePipeline(key, new PipelineDefinition
        {
            Schedule = new PipelineScheduleConfig { Enabled = enabled, IntervalMinutes = interval, Mode = mode, AllowAutoScripts = scripts }
        });

    private PipelineSchedulerService Create(Func<PipelineRunRequest, CancellationToken, Task> run) =>
        new(_store, run, () => _now, NullLogger<PipelineSchedulerService>.Instance);

    private async Task TickAsync(PipelineSchedulerService svc, CancellationToken ct = default)
    {
        svc.CheckAndStartDuePipelines(ct);
        await svc.WaitForRunsAsync();
    }

    [Fact]
    public async Task DeletedThenRecreatedPipelineStartsAFreshInterval()
    {
        var runs = 0;
        var svc = Create((_, _) => { Interlocked.Increment(ref runs); return Task.CompletedTask; });
        Save("job", true, 10);
        await TickAsync(svc); // baseline
        _store.DeletePipeline("job");
        _now += TimeSpan.FromMinutes(30);
        await TickAsync(svc); // gone: baseline forgotten
        Save("job", true, 10);
        await TickAsync(svc); // fresh baseline
        Assert.Equal(0, runs);
        _now += TimeSpan.FromMinutes(10);
        await TickAsync(svc);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task LengtheningTheIntervalAlsoStartsAFreshBaseline()
    {
        var runs = 0;
        var svc = Create((_, _) => { Interlocked.Increment(ref runs); return Task.CompletedTask; });
        Save("job", true, 5);
        await TickAsync(svc);
        _now += TimeSpan.FromMinutes(4);
        Save("job", true, 60);
        _now += TimeSpan.FromMinutes(2); // 6 min after the first baseline: due under the old interval only
        await TickAsync(svc);
        Assert.Equal(0, runs);
        _now += TimeSpan.FromMinutes(59);
        await TickAsync(svc);
        Assert.Equal(0, runs);
        _now += TimeSpan.FromMinutes(1);
        await TickAsync(svc);
        Assert.Equal(1, runs);
    }

    [Fact]
    public async Task DisabledOrZeroIntervalPipelinesNeverRun()
    {
        var runs = 0;
        var svc = Create((_, _) => { Interlocked.Increment(ref runs); return Task.CompletedTask; });
        Save("off", false, 1);
        Save("zero", true, 0);
        for (var i = 0; i < 5; i++)
        {
            await TickAsync(svc);
            _now += TimeSpan.FromHours(1);
        }
        Assert.Equal(0, runs);
    }

    [Theory]
    [InlineData("live", "live")]
    [InlineData("LIVE", "live")]
    [InlineData("mock", "mock")]
    [InlineData("weird", "mock")]
    public async Task RunRequestCarriesTheSavedScheduleSettings(string savedMode, string expectedMode)
    {
        PipelineRunRequest? seen = null;
        var svc = Create((req, _) => { seen = req; return Task.CompletedTask; });
        Save("ops/job", true, 15, savedMode, scripts: true);
        await TickAsync(svc);
        _now += TimeSpan.FromMinutes(15);
        await TickAsync(svc);

        Assert.NotNull(seen);
        Assert.Equal("ops/job", seen!.PipelineKey);
        Assert.Equal(expectedMode, seen.Mode);
        Assert.False(seen.DryRun);
        Assert.True(seen.AutoRunPostActions);
        Assert.True(seen.AllowAutoScripts);
        Assert.NotNull(seen.Pipeline);
    }

    [Fact]
    public async Task CancelledRunIsDrainedAndDoesNotBlockTheNextRun()
    {
        var started = new TaskCompletionSource();
        var observedCancel = false;
        var calls = 0;
        var svc = Create(async (_, ct) =>
        {
            if (Interlocked.Increment(ref calls) > 1) return; // later runs finish at once
            started.TrySetResult();
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { observedCancel = true; throw; }
        });
        Save("job", true, 1);
        using var cts = new CancellationTokenSource();
        svc.CheckAndStartDuePipelines(cts.Token);
        _now += TimeSpan.FromMinutes(1);
        svc.CheckAndStartDuePipelines(cts.Token);
        await started.Task.WaitAsync(TimeSpan.FromSeconds(10));

        cts.Cancel();
        await svc.WaitForRunsAsync().WaitAsync(TimeSpan.FromSeconds(10)); // OCE is swallowed, not rethrown
        Assert.True(observedCancel);

        // A cancelled token starts nothing.
        _now += TimeSpan.FromMinutes(1);
        await TickAsync(svc, cts.Token);
        Assert.Equal(1, Volatile.Read(ref calls));

        // The cancelled run is no longer marked as running, so the next due tick starts it again.
        await TickAsync(svc);
        Assert.Equal(2, Volatile.Read(ref calls));
    }

    [Fact]
    public async Task ARunThatOutlivesManyIntervalsIsStartedOnlyOnce()
    {
        var gate = new TaskCompletionSource();
        var starts = 0;
        var svc = Create(async (_, _) => { Interlocked.Increment(ref starts); await gate.Task; });
        Save("job", true, 1);
        svc.CheckAndStartDuePipelines(default);
        for (var i = 0; i < 10; i++)
        {
            _now += TimeSpan.FromMinutes(1);
            svc.CheckAndStartDuePipelines(default);
        }
        // The run starts in the background: on a busy PC it may not have got going yet.
        for (var i = 0; i < 1000 && Volatile.Read(ref starts) == 0; i++) await Task.Delay(10);
        gate.SetResult();
        await svc.WaitForRunsAsync();
        Assert.Equal(1, Volatile.Read(ref starts));
    }
}
