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

public sealed class WindowsPipelineTasks(DecisionProfileStore profiles, PipelineStore pipelines)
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
        var name = "DecisionStudio-" + key.Replace('/', '-');
        using var user = WindowsIdentity.GetCurrent();
        var root = pipelines.RootDirectory;
        var source = "DecisionStudio/pipeline/v1/" + user.User!.Value + "/" +
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Path.Combine(root, key).ToUpperInvariant())));
        dynamic scheduler = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service", true)!)!;
        scheduler.Connect();
        dynamic folder = scheduler.GetFolder(@"\");
        object? existing;
        try { existing = folder.GetTask(name); }
        catch (Exception ex) when (ex.HResult == unchecked((int)0x80070002)) { existing = null; }

        var status = existing == null ? new TaskStatusInfo("absent") : ReadTask(existing, source);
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
        if (request.Schedule is not { } expected || schedule.IntervalMinutes is < 1 or > 10080
            || schedule.Mode is not ("mock" or "live") || schedule.Enabled != expected.Enabled
            || schedule.IntervalMinutes != expected.IntervalMinutes || schedule.Mode != expected.Mode
            || schedule.AllowAutoScripts != expected.AllowAutoScripts) return new("saveFirst");

        var (exe, project) = DecisionWebApp.FindCli();
        if (exe == null && project == null) return new("missing");
        var xml = BuildXml(key, source, schedule, profiles.RootDirectory, root, exe, project);
        // TASK_CREATE / TASK_UPDATE are deliberately distinct. Interactive token, no stored password.
        object registered = folder.RegisterTask(name, xml, request.Operation == "create" ? 2 : 4, user.Name, null, 3);
        return ReadTask(registered, source);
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
            E("Settings", E("MultipleInstancesPolicy", "IgnoreNew")),
            E("Actions", new XAttribute("Context", "Author"), E("Exec", E("Command", exe ?? "dotnet.exe"),
                E("Arguments", args), E("WorkingDirectory", Directory.GetCurrentDirectory())))).ToString();
    }
}
