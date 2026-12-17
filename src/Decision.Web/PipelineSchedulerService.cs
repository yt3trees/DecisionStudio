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
    private readonly PipelineExecutionService _pipelineService;
    private readonly ILogger<PipelineSchedulerService> _logger;
    private readonly ConcurrentDictionary<string, DateTimeOffset> _lastRuns = new(StringComparer.OrdinalIgnoreCase);

    public PipelineSchedulerService(
        PipelineStore pipelineStore,
        PipelineExecutionService pipelineService,
        ILogger<PipelineSchedulerService> logger)
    {
        _pipelineStore = pipelineStore;
        _pipelineService = pipelineService;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await CheckAndRunDuePipelinesAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }

    private async Task CheckAndRunDuePipelinesAsync(CancellationToken cancellationToken)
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

        var now = DateTimeOffset.UtcNow;
        foreach (var doc in pipelines)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                break;
            }

            var sched = doc.Pipeline.Schedule;
            if (sched is null || !sched.Enabled || sched.IntervalMinutes <= 0)
            {
                continue;
            }

            var lastRun = _lastRuns.GetValueOrDefault(doc.PipelineKey, DateTimeOffset.MinValue);
            if (lastRun == DateTimeOffset.MinValue)
            {
                // On first discovery after server boot, record baseline so we don't fire immediately on startup.
                _lastRuns[doc.PipelineKey] = now;
                continue;
            }

            if (now - lastRun < TimeSpan.FromMinutes(Math.Max(1, sched.IntervalMinutes)))
            {
                continue;
            }

            _lastRuns[doc.PipelineKey] = now;
            try
            {
                _logger.LogInformation("Running scheduled pipeline '{PipelineKey}' (mode={Mode}).", doc.PipelineKey, sched.Mode);
                await _pipelineService.ExecutePipelineAsync(
                    new PipelineRunRequest
                    {
                        PipelineKey = doc.PipelineKey,
                        Pipeline = doc.Pipeline,
                        Mode = string.Equals(sched.Mode, "live", StringComparison.OrdinalIgnoreCase) ? "live" : "mock",
                        DryRun = false,
                        AutoRunPostActions = true,
                        AllowAutoScripts = sched.AllowAutoScripts
                    },
                    cancellationToken);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Scheduled pipeline '{PipelineKey}' failed.", doc.PipelineKey);
            }
        }
    }
}
