using System.Collections.Concurrent;
using System.Diagnostics;
using Decision.Core.Portable;
using Decision.Core.Storage;

namespace Decision.Web;

public sealed class PortableAnalyzeRequest
{
    public string? PipelineKey { get; set; }
    public bool IncludeRuntime { get; set; } = true;
    public bool IncludeTests { get; set; } = true;
    public bool IncludeSampleInput { get; set; }
}

public sealed class PortableExportRequest
{
    public string? PipelineKey { get; set; }
    public bool IncludeRuntime { get; set; } = true;
    public bool IncludeTests { get; set; } = true;
    public bool IncludeSampleInput { get; set; }
    public string? OutputDirectory { get; set; }
    public bool CreateZip { get; set; } = true;
}

/// <summary>One background export. Fields are updated from the worker task and read by the status endpoint.</summary>
public sealed class PortableExportJob
{
    public required string Id { get; init; }
    public required string OutputDirectory { get; set; }
    public DateTimeOffset StartedAt { get; init; } = DateTimeOffset.Now;
    public volatile string Status = "running";
    public volatile string Phase = "copy-definitions";
    public CancellationTokenSource Cts { get; } = new();
    public long BytesCopied;
    public long TotalBytes;
    public string? ZipPath;
    public string? Error;
    public IReadOnlyList<PortableWarning> Warnings = [];
}

/// <summary>
/// In-memory registry of portable export jobs (singleton). The client only ever refers to a job by id,
/// so folders to open or zips to download always come from the server's own records.
/// </summary>
public sealed class PortableExportJobStore
{
    private const int MaxJobs = 20;
    private readonly ConcurrentDictionary<string, PortableExportJob> _jobs = new(StringComparer.Ordinal);

    /// <summary>Opens a folder in the file manager. Replaceable so tests never launch Explorer.</summary>
    public Func<string, bool> FolderLauncher { get; set; } = LaunchExplorer;

    public PortableExportJob? Get(string id) => _jobs.TryGetValue(id, out var job) ? job : null;

    public PortableExportJob Start(PipelinePortableExporter exporter, string pipelineKey, PortableExportOptions options, string outputDirectory)
    {
        var job = new PortableExportJob { Id = Guid.NewGuid().ToString("N"), OutputDirectory = outputDirectory };
        _jobs[job.Id] = job;
        Trim();

        var progress = new SyncProgress(p =>
        {
            job.Phase = MapPhase(p.Phase);
            Interlocked.Exchange(ref job.BytesCopied, p.BytesCopied);
            Interlocked.Exchange(ref job.TotalBytes, p.TotalBytes);
        });

        _ = Task.Run(async () =>
        {
            try
            {
                var result = await exporter.ExportAsync(pipelineKey, options, progress, job.Cts.Token);
                job.OutputDirectory = result.OutputDirectory;
                job.ZipPath = result.ZipPath;
                job.Warnings = result.Plan.Warnings;
                Interlocked.Exchange(ref job.TotalBytes, result.TotalBytes);
                Interlocked.Exchange(ref job.BytesCopied, result.TotalBytes);
                job.Phase = "done";
                job.Status = "completed";
            }
            catch (OperationCanceledException)
            {
                // ExportAsync has already removed everything it wrote by the time the exception reaches us.
                job.Status = "cancelled";
            }
            catch (Exception ex)
            {
                job.Error = ex.Message;
                job.Status = "failed";
            }
            finally
            {
                job.Cts.Dispose();
            }
        });
        return job;
    }

    /// <summary>Asks a running job to stop. Returns false when the job is unknown; a finished job is left as it is.</summary>
    public bool Cancel(string id)
    {
        var job = Get(id);
        if (job is null) return false;
        if (job.Status == "running")
        {
            try { job.Cts.Cancel(); } catch (ObjectDisposedException) { }
        }
        return true;
    }

    public bool Reveal(PortableExportJob job)
    {
        if (!Directory.Exists(job.OutputDirectory)) return false;
        return FolderLauncher(job.OutputDirectory);
    }

    public static string MapPhase(string corePhase) => corePhase switch
    {
        "runtime" => "copy-runtime",
        "docs" => "docs",
        "zip" => "zip",
        "done" => "done",
        _ => "copy-definitions" // prepare / definitions / files
    };

    private void Trim()
    {
        if (_jobs.Count <= MaxJobs) return;
        foreach (var old in _jobs.Values
                     .Where(j => j.Status != "running")
                     .OrderBy(j => j.StartedAt)
                     .Take(_jobs.Count - MaxJobs))
        {
            _jobs.TryRemove(old.Id, out _);
        }
    }

    private static bool LaunchExplorer(string folder)
    {
        try
        {
            var fullPath = Path.GetFullPath(folder);
            string command;
            if (OperatingSystem.IsWindows())
            {
                command = "explorer.exe";
            }
            else if (OperatingSystem.IsMacOS())
            {
                command = "open";
            }
            else if (OperatingSystem.IsLinux())
            {
                command = "xdg-open";
            }
            else
            {
                return false;
            }
            var psi = new ProcessStartInfo(command) { UseShellExecute = false };
            psi.ArgumentList.Add(fullPath);
            using var process = Process.Start(psi);
            return process is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            return false;
        }
    }

    // Progress<T> posts to the thread pool and can reorder updates; report inline instead.
    private sealed class SyncProgress(Action<PortableExportProgress> onReport) : IProgress<PortableExportProgress>
    {
        public void Report(PortableExportProgress value) => onReport(value);
    }
}

internal static class PortableExportEndpoints
{
    public static void AddServices(IServiceCollection services)
    {
        services.AddSingleton<PortableExportJobStore>();
    }

    public static void Map(RouteGroupBuilder api)
    {
        api.MapPost("/pipelines/portable/analyze", (PortableAnalyzeRequest req, DecisionProfileStore profiles, PipelineStore pipelines) =>
        {
            if (string.IsNullOrWhiteSpace(req?.PipelineKey))
            {
                return Results.BadRequest(new { error = "pipelineKey is required" });
            }
            try
            {
                var plan = new PipelinePortableExporter(profiles, pipelines).Analyze(req.PipelineKey.Trim(), new PortableExportOptions
                {
                    IncludeRuntime = req.IncludeRuntime,
                    IncludeTests = req.IncludeTests,
                    IncludeSampleInput = req.IncludeSampleInput
                });
                return Results.Ok(PortableAnalysisView.From(plan));
            }
            catch (PortableExportException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        api.MapPost("/pipelines/portable/export", (PortableExportRequest req, DecisionProfileStore profiles, PipelineStore pipelines, PortableExportJobStore jobs) =>
        {
            if (string.IsNullOrWhiteSpace(req?.PipelineKey))
            {
                return Results.BadRequest(new { error = "pipelineKey is required" });
            }
            try
            {
                var exporter = new PipelinePortableExporter(profiles, pipelines);
                var options = new PortableExportOptions
                {
                    OutputDirectory = string.IsNullOrWhiteSpace(req.OutputDirectory) ? null : req.OutputDirectory.Trim(),
                    IncludeRuntime = req.IncludeRuntime,
                    IncludeTests = req.IncludeTests,
                    IncludeSampleInput = req.IncludeSampleInput,
                    CreateZip = req.CreateZip
                };
                var plan = exporter.Analyze(req.PipelineKey.Trim(), options);
                if (options.IncludeRuntime && !plan.Runtime.Found)
                {
                    return Results.BadRequest(new
                    {
                        error = OperatingSystem.IsWindows()
                            ? "同梱用の Decision.Cli.exe (自己完結版) が見つかりません。publish.cmd で発行してから実行するか、「定義のみ」(ランタイムを含めない) で出力してください。"
                            : "実行ファイル同梱版 (Decision.Cli.exe / run.cmd) は Windows 専用です。macOS / Linux では「定義のみ」(ランタイムを含めない) で出力してください。"
                    });
                }
                var outDir = exporter.ValidateOutputDirectory(plan.OutputDirectory);
                options.OutputDirectory = outDir;
                if (PipelinePortableExporter.IsOutputReserved(outDir))
                {
                    return Results.BadRequest(new { error = $"この出力先は別の書き出しが使用中です。別の出力先を指定するか、完了を待ってください: {outDir}" });
                }
                var job = jobs.Start(exporter, req.PipelineKey.Trim(), options, outDir);
                return Results.Accepted($"/api/pipelines/portable/export/{job.Id}", new { jobId = job.Id });
            }
            catch (PortableExportException ex)
            {
                return Results.BadRequest(new { error = ex.Message });
            }
        });

        api.MapGet("/pipelines/portable/export/{jobId}", (string jobId, PortableExportJobStore jobs) =>
        {
            var job = jobs.Get(jobId);
            if (job is null) return Results.NotFound(new { error = "Export job not found." });
            return Results.Ok(new
            {
                status = job.Status,
                phase = job.Phase,
                bytesCopied = Interlocked.Read(ref job.BytesCopied),
                totalBytes = Interlocked.Read(ref job.TotalBytes),
                outputDirectory = job.OutputDirectory,
                zipPath = job.ZipPath,
                error = job.Error,
                warnings = job.Warnings
            });
        });

        api.MapGet("/pipelines/portable/export/{jobId}/download", (string jobId, PortableExportJobStore jobs) =>
        {
            var job = jobs.Get(jobId);
            if (job is null || job.Status != "completed" || string.IsNullOrEmpty(job.ZipPath) || !File.Exists(job.ZipPath))
            {
                return Results.NotFound(new { error = "No zip is available for this export job." });
            }
            return Results.File(job.ZipPath, "application/zip", Path.GetFileName(job.ZipPath));
        });

        api.MapPost("/pipelines/portable/export/{jobId}/cancel", (string jobId, PortableExportJobStore jobs) =>
        {
            if (!jobs.Cancel(jobId)) return Results.NotFound(new { error = "Export job not found." });
            return Results.Ok(new { status = jobs.Get(jobId)?.Status });
        });

        api.MapPost("/pipelines/portable/export/{jobId}/reveal", (string jobId, PortableExportJobStore jobs) =>
        {
            var job = jobs.Get(jobId);
            if (job is null) return Results.NotFound(new { error = "Export job not found." });
            return jobs.Reveal(job)
                ? Results.Ok(new { })
                : Results.BadRequest(new { error = "出力フォルダを開けませんでした。" });
        });
    }
}
