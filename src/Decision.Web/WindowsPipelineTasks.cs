using System.Net;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using Decision.Core.Models;
using Decision.Core.Storage;

namespace Decision.Web;

public sealed record TaskRequest(string Key, string Operation, string? Revision = null,
    PipelineScheduleConfig? Schedule = null, bool Confirmed = false);

public sealed record TaskStatusInfo(string State, string? Revision = null, int? Minutes = null,
    string? Mode = null, bool Scripts = false, DateTime? NextRun = null, bool Enabled = true);

/// <summary>Result of removing the Windows tasks that belonged to pipelines that were deleted or re-keyed.</summary>
public sealed record PipelineTaskCleanup(int Removed, IReadOnlyList<string> Warnings)
{
    public static readonly PipelineTaskCleanup None = new(0, []);
}

/// <summary>Seam so API tests never touch the real Task Scheduler.</summary>
public interface IPipelineTaskCleaner
{
    /// <summary>Best-effort: removes only tasks this app registered for the given (old) pipeline keys. Never throws.</summary>
    PipelineTaskCleanup RemoveForKeys(IReadOnlyCollection<string> pipelineKeys);
}

public sealed class WindowsPipelineTasks(DecisionProfileStore profiles, PipelineStore pipelines,
    ILogger<WindowsPipelineTasks> logger) : IPipelineTaskCleaner
{
    private readonly object _gate = new();
    private static readonly XNamespace Ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";

    public static IResult Handle(HttpRequest http, TaskRequest request, WindowsPipelineTasks tasks,
        ILogger<WindowsPipelineTasks> log)
    {
        var ip = http.HttpContext.Connection.RemoteIpAddress;
        if (ip is null || !IPAddress.IsLoopback(ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip)
            || !Uri.TryCreate(http.Headers.Origin, UriKind.Absolute, out var origin) || !origin.IsLoopback
            || !string.Equals(origin.GetLeftPart(UriPartial.Authority), $"{http.Scheme}://{http.Host}", StringComparison.OrdinalIgnoreCase)
            || http.Headers["X-Decision-Studio"] != "schedule")
            return Results.StatusCode(403);
        if (!OperatingSystem.IsWindows()) return Results.Ok(new TaskStatusInfo("unsupported"));
        if (request.Operation is not ("status" or "create" or "update" or "delete")
            || (request.Operation != "status" && !request.Confirmed) || string.IsNullOrWhiteSpace(request.Key))
            return Results.BadRequest();
        try
        {
            lock (tasks._gate) return Results.Ok(tasks.Process(request));
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "Windows task {Operation} failed for {Key}", request.Operation, request.Key);
            return Results.Ok(new TaskStatusInfo(ex.HResult == unchecked((int)0x80070005) ? "denied" : "error"));
        }
    }

    [SupportedOSPlatform("windows")]
    private TaskStatusInfo Process(TaskRequest request)
    {
        var key = PipelineStore.ValidateAndNormalizeKey(request.Key);
        using var user = WindowsIdentity.GetCurrent();
        var root = pipelines.RootDirectory;
        var source = SourceFor(user.User!.Value, root, key);
        dynamic folder = OpenRootFolder();
        var (name, status) = ((string, TaskStatusInfo))Resolve(folder, key, source);
        if (request.Operation == "status") return status;
        if (!CanChange(status, request)) return new("changed");
        if (request.Operation == "delete")
        {
            folder.DeleteTask(name, 0);
            return new("absent");
        }

        var saved = pipelines.GetPipeline(key);
        if (saved == null || !string.Equals(saved.PipelineKey, key, StringComparison.OrdinalIgnoreCase)
            || root != pipelines.RootDirectory) return new("saveFirst");
        var schedule = saved.Pipeline.Schedule;
        if (CheckSchedule(schedule, request.Schedule) is { } rejected) return new(rejected);

        var (exe, project) = DecisionWebApp.FindCli();
        if (exe == null && project == null) return new("missing");
        var xml = BuildXml(key, source, schedule, profiles.RootDirectory, root, exe, project);
        // TASK_CREATE / TASK_UPDATE are deliberately distinct. Interactive token, no stored password.
        object registered = folder.RegisterTask(name, xml, request.Operation == "create" ? 2 : 4, user.Name, null, 3);
        return ReadTask(registered, source);
    }

    /// <summary>"invalidInterval" when the saved interval is outside 1..10080, "saveFirst" when the form differs from what is saved, else null.</summary>
    public static string? CheckSchedule(PipelineScheduleConfig saved, PipelineScheduleConfig? expected)
    {
        if (saved.IntervalMinutes is < 1 or > 10080) return "invalidInterval";
        if (expected is null || saved.Mode is not ("mock" or "live") || saved.Enabled != expected.Enabled
            || saved.IntervalMinutes != expected.IntervalMinutes || saved.Mode != expected.Mode
            || saved.AllowAutoScripts != expected.AllowAutoScripts) return "saveFirst";
        return null;
    }

    [SupportedOSPlatform("windows")]
    private static object OpenRootFolder()
    {
        dynamic scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        scheduler.Connect();
        return scheduler.GetFolder(@"\");
    }

    private static string SourceFor(string userSid, string root, string key) =>
        "DecisionStudio/pipeline/v1/" + userSid + "/" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.Combine(root, key).ToUpperInvariant())));

    public static string TaskName(string key) => "DecisionStudio-" + key.Replace('/', '-');

    /// <summary>Used only when <see cref="TaskName"/> is already taken by a task of a different key (e.g. a/b-c vs a-b/c).</summary>
    public static string AlternateTaskName(string key) => TaskName(key) + "-" +
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToUpperInvariant())))[..8];

    /// <summary>
    /// Keeps the legacy name whenever it is free or already ours, so existing registrations keep working;
    /// falls back to the disambiguated name when the legacy name belongs to something else.
    /// </summary>
    public static string ChooseName(string key, Func<string, TaskStatusInfo> lookup)
    {
        var primary = TaskName(key);
        var primaryStatus = lookup(primary);
        if (primaryStatus.State == "registered") return primary;
        var alternate = AlternateTaskName(key);
        if (lookup(alternate).State == "registered") return alternate;
        return primaryStatus.State == "absent" ? primary : alternate;
    }

    [SupportedOSPlatform("windows")]
    private static (string Name, TaskStatusInfo Status) Resolve(dynamic folder, string key, string source)
    {
        TaskStatusInfo Lookup(string name)
        {
            object? existing;
            try { existing = folder.GetTask(name); }
            catch (Exception ex) when (ex.HResult == unchecked((int)0x80070002)) { existing = null; }
            return existing == null ? new TaskStatusInfo("absent") : ReadTask(existing, source);
        }

        var chosen = ChooseName(key, Lookup);
        return (chosen, Lookup(chosen));
    }

    public PipelineTaskCleanup RemoveForKeys(IReadOnlyCollection<string> pipelineKeys)
    {
        if (!OperatingSystem.IsWindows() || pipelineKeys.Count == 0) return PipelineTaskCleanup.None;
        var removed = 0;
        var warnings = new List<string>();
        lock (_gate)
        {
            foreach (var raw in pipelineKeys)
            {
                try
                {
                    removed += RemoveOne(raw) ? 1 : 0;
                }
                catch (Exception ex)
                {
                    logger.LogWarning(ex, "Failed to remove the Windows task of pipeline {Key}", raw);
                    warnings.Add($"{raw}: {ex.Message}");
                }
            }
        }
        return new PipelineTaskCleanup(removed, warnings);
    }

    [SupportedOSPlatform("windows")]
    private bool RemoveOne(string rawKey)
    {
        var key = PipelineStore.ValidateAndNormalizeKey(rawKey);
        using var user = WindowsIdentity.GetCurrent();
        var source = SourceFor(user.User!.Value, pipelines.RootDirectory, key);
        dynamic folder = OpenRootFolder();
        var (name, status) = ((string, TaskStatusInfo))Resolve(folder, key, source);
        // Only a task that carries this app's identity for exactly this root+key is ours to remove.
        if (status.State != "registered") return false;
        folder.DeleteTask(name, 0);
        logger.LogInformation("Removed Windows task {Name} for pipeline {Key}", name, key);
        return true;
    }

    public static bool CanChange(TaskStatusInfo current, TaskRequest request) =>
        request.Confirmed && request.Operation switch
        {
            "create" => current.State == "absent",
            "update" or "delete" => current.State == "registered" && current.Revision != null && current.Revision == request.Revision,
            _ => false
        };

    private static TaskStatusInfo ReadTask(dynamic task, string source)
    {
        DateTime next = task.NextRunTime;
        return Inspect((string)task.Xml, source, next.Year > 1900 ? next : null);
    }

    public static TaskStatusInfo Inspect(string xml, string source, DateTime? next)
    {
        var task = XElement.Parse(xml);
        if (task.Element(Ns + "RegistrationInfo")?.Element(Ns + "Source")?.Value != source)
            return new("conflict");
        var args = task.Descendants(Ns + "Arguments").SingleOrDefault()?.Value ?? "";
        var interval = task.Descendants(Ns + "Interval").FirstOrDefault(e => e.Parent?.Name == Ns + "Repetition");
        var enabled = task.Element(Ns + "Settings")?.Element(Ns + "Enabled")?.Value != "false";
        return new("registered", Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(xml))),
            interval == null ? null : (int)XmlConvert.ToTimeSpan(interval.Value).TotalMinutes,
            args.Contains(" --mode live --exact-key") ? "live" : "mock",
            args.EndsWith(" --allow-scripts", StringComparison.Ordinal), enabled ? next : null, enabled);
    }

    public static string BuildXml(string key, string source, PipelineScheduleConfig schedule, string profilesDir,
        string pipelinesDir, string? exe, string? project)
    {
        static string Quote(string s) => "\"" + s + new string('\\', s.Length - s.TrimEnd('\\').Length) + "\"";
        var prefix = exe == null ? $"run --project {Quote(project!)} -- " : "";
        var args = prefix + "pipeline-run " + (key.StartsWith('-') ? "--profile " : "") + Quote(key)
            + $" --mode {schedule.Mode} --exact-key --profiles {Quote(profilesDir)} --pipelines {Quote(pipelinesDir)}"
            + (schedule.AllowAutoScripts ? " --allow-scripts" : "");
        var start = DateTime.Now.AddMinutes(schedule.IntervalMinutes).ToString("yyyy-MM-ddTHH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
        static XElement E(string name, params object[] values) => new(Ns + name, values);
        return E("Task", new XAttribute("version", "1.2"),
            E("RegistrationInfo", E("Description", "Decision Studio: " + key), E("Source", source)),
            E("Triggers", E("TimeTrigger", E("Repetition", E("Interval", $"PT{schedule.IntervalMinutes}M")), E("StartBoundary", start))),
            E("Principals", E("Principal", new XAttribute("id", "Author"), E("LogonType", "InteractiveToken"), E("RunLevel", "LeastPrivilege"))),
            // Laptops on battery must keep running the schedule. A 24 h cap lets a hung run be killed
            // (MultipleInstancesPolicy=IgnoreNew would otherwise block every later run), while still
            // covering large live batches; the Task Scheduler default of 72 h is needlessly long.
            E("Settings", E("MultipleInstancesPolicy", "IgnoreNew"), E("DisallowStartIfOnBatteries", "false"),
                E("StopIfGoingOnBatteries", "false"), E("ExecutionTimeLimit", "PT24H")),
            E("Actions", new XAttribute("Context", "Author"), E("Exec", E("Command", exe ?? "dotnet.exe"),
                E("Arguments", args), E("WorkingDirectory", Directory.GetCurrentDirectory())))).ToString();
    }
}
