using Decision.Core.Engine;
using Decision.Core.Models;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;

namespace Decision.Web;

public enum ActivityKind { Decision, Batch, Test, Preprocess, Pipeline, PostAction, Chat }

public sealed record ActivityReport(
    ActivityKind Kind,
    string? Name = null,
    bool Failed = false,
    int PendingApprovals = 0,
    int? Processed = null,
    int Errors = 0,
    int Proposals = 0,
    bool Scheduled = false);

/// <summary>Tracks the runs in progress so a host (the desktop app) can show them on the taskbar and notify.</summary>
public sealed class AppActivity
{
    private readonly object _gate = new();
    private int _running;

    public event Action<int>? RunningChanged;
    public event Action<ActivityReport>? Completed;

    public int Running
    {
        get { lock (_gate) return _running; }
    }

    public void Begin()
    {
        int running;
        lock (_gate) running = ++_running;
        RunningChanged?.Invoke(running);
    }

    /// <summary>A null report ends the run without a notification (cancelled or dry run).</summary>
    public void End(ActivityReport? report)
    {
        int running;
        lock (_gate) running = --_running;
        RunningChanged?.Invoke(running);
        if (report is not null) Completed?.Invoke(report);
    }

    public static ActivityReport ForPipeline(PipelineRunResult run, bool scheduled = false) => new(
        ActivityKind.Pipeline,
        run.PipelineName,
        Failed: !string.IsNullOrEmpty(run.ErrorMessage),
        PendingApprovals: run.PostActionResults.Count(r => r.Status == "pending_approval"),
        Processed: run.ProcessedCount,
        Errors: run.ErrorCount,
        Scheduled: scheduled);
}

internal static class AppActivityEndpoints
{
    private const string ReportKey = "Decision.ActivityReport";
    private const string SilentHeader = "X-Silent-Activity";

    /// <summary>For streaming handlers, whose outcome is not in the returned result.</summary>
    public static void ReportActivity(this HttpContext http, ActivityReport report) => http.Items[ReportKey] = report;

    public static RouteHandlerBuilder TracksActivity(this RouteHandlerBuilder builder, ActivityKind kind) =>
        builder.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var activity = http.RequestServices.GetRequiredService<AppActivity>();
            var silent = http.Request.Headers.ContainsKey(SilentHeader);
            var dryRun = context.Arguments.Any(a => a is PipelineRunRequest { DryRun: true } or DraftFolderExecuteRequest { DryRun: true });
            ActivityReport? report = new(kind, Failed: true);
            activity.Begin();
            try
            {
                var result = await next(context);
                report = http.Items[ReportKey] as ActivityReport ?? Describe(kind, result);
                return result;
            }
            finally
            {
                activity.End(silent || dryRun || http.RequestAborted.IsCancellationRequested ? null : report);
            }
        });

    private static ActivityReport Describe(ActivityKind kind, object? result)
    {
        if (result is IStatusCodeHttpResult { StatusCode: >= 400 }) return new(kind, Failed: true);
        return (result as IValueHttpResult)?.Value switch
        {
            PipelineRunResult run => AppActivity.ForPipeline(run),
            _ => new(kind)
        };
    }
}
