using System.Collections.Concurrent;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Decision.Web;

public sealed class PipelineSchedulerService : BackgroundService
{
    private readonly PipelineStore _pipelineStore;
    private readonly Func<PipelineRunRequest, CancellationToken, Task> _run;
    private readonly Func<DateTimeOffset> _clock;
    private readonly ILogger<PipelineSchedulerService> _logger;
    // Baseline per pipeline: when the interval started counting, and which interval it was counted for.
    private readonly ConcurrentDictionary<string, (DateTimeOffset Since, int IntervalMinutes)> _lastRuns = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Task> _running = new(StringComparer.OrdinalIgnoreCase);

    public PipelineSchedulerService(
        PipelineStore pipelineStore,
        PipelineExecutionService pipelineService,
        AppActivity activity,
        ILogger<PipelineSchedulerService> logger)
        : this(pipelineStore, (req, ct) => RunTrackedAsync(activity, pipelineService, req, ct), () => DateTimeOffset.UtcNow, logger)
    {
    }

    private static async Task RunTrackedAsync(AppActivity activity, PipelineExecutionService service, PipelineRunRequest request, CancellationToken ct)
    {
        ActivityReport? report = new(ActivityKind.Pipeline, request.Pipeline?.Name, Failed: true, Scheduled: true);
        activity.Begin();
        try
        {
            var result = await service.ExecutePipelineAsync(request, ct);
            // Nothing new is nothing to tell.
            report = result is { NewOnly: not null, TotalRecords: 0, ErrorMessage: null } ? null : AppActivity.ForPipeline(result, scheduled: true);
        }
        finally
        {
            activity.End(ct.IsCancellationRequested ? null : report);
        }
    }

    // Seam for tests: no real pipeline engine and a controllable clock.
    internal PipelineSchedulerService(
        PipelineStore pipelineStore,
        Func<PipelineRunRequest, CancellationToken, Task> run,
        Func<DateTimeOffset> clock,
        ILogger<PipelineSchedulerService> logger)
    {
        _pipelineStore = pipelineStore;
        _run = run;
        _clock = clock;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                CheckAndStartDuePipelines(stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }

        // Runs received the same stopping token; give them a chance to finish unwinding.
        await WaitForRunsAsync();
    }

    internal Task WaitForRunsAsync() => Task.WhenAll(_running.Values.ToArray());

    /// <summary>Starts every due run without awaiting it; a pipeline whose previous run is still going is skipped.</summary>
    internal void CheckAndStartDuePipelines(CancellationToken cancellationToken)
    {
        List<StoredPipelineDocument> pipelines;
        try
        {
            pipelines = _pipelineStore.ListAllPipelines();
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to list pipelines for scheduler tick.");
            return;
        }

        var now = _clock();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var doc in pipelines)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            seen.Add(doc.PipelineKey);
            var sched = doc.Pipeline.Schedule;
            if (sched is null || !sched.Enabled || sched.IntervalMinutes <= 0)
            {
                // Forget the baseline so re-enabling later starts a fresh interval instead of firing at once.
                _lastRuns.TryRemove(doc.PipelineKey, out _);
                continue;
            }

            var interval = Math.Max(1, sched.IntervalMinutes);
            if (!_lastRuns.TryGetValue(doc.PipelineKey, out var baseline) || baseline.IntervalMinutes != interval)
            {
                // First discovery (server boot, newly enabled, or interval changed): the next run is one interval from now.
                _lastRuns[doc.PipelineKey] = (now, interval);
                continue;
            }

            if (now - baseline.Since < TimeSpan.FromMinutes(interval))
            {
                continue;
            }

            if (_running.ContainsKey(doc.PipelineKey))
            {
                _logger.LogInformation("Skipping scheduled pipeline '{PipelineKey}': previous run is still in progress.", doc.PipelineKey);
                continue;
            }

            _lastRuns[doc.PipelineKey] = (now, interval);
            var request = new PipelineRunRequest
            {
                PipelineKey = doc.PipelineKey,
                Pipeline = doc.Pipeline,
                Mode = string.Equals(sched.Mode, "live", StringComparison.OrdinalIgnoreCase) ? "live" : "mock",
                DryRun = false,
                AutoRunPostActions = true,
                AllowAutoScripts = sched.AllowAutoScripts,
                Scheduled = true
            };
            var registered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            _running[doc.PipelineKey] = RunAsync(request, sched.Mode, registered.Task, cancellationToken);
            registered.SetResult();
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return; // an interrupted pass did not see every pipeline: keep the baselines of the ones it skipped
        }

        foreach (var key in _lastRuns.Keys.Where(k => !seen.Contains(k)).ToList())
        {
            _lastRuns.TryRemove(key, out _);
        }
    }

    private async Task RunAsync(PipelineRunRequest request, string mode, Task registered, CancellationToken cancellationToken)
    {
        try
        {
            // Wait until the caller has registered this run, so the cleanup below can never precede the registration.
            await registered;
            _logger.LogInformation("Running scheduled pipeline '{PipelineKey}' (mode={Mode}).", request.PipelineKey, mode);
            await _run(request, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Shutdown.
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Scheduled pipeline '{PipelineKey}' failed.", request.PipelineKey);
        }
        finally
        {
            _running.TryRemove(request.PipelineKey!, out _);
        }
    }
}
