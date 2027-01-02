using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;
using Decision.Core.Models;
using Decision.Core.Storage;

namespace Decision.Core.Engine;

/// <summary>Optional calendar trigger for launchd <c>StartCalendarInterval</c>.</summary>
public sealed record LaunchdCalendarSchedule(int Hour = 9, int Minute = 0, int? Weekday = null);

/// <summary>Cross-platform schedule template builder for Windows Task Scheduler, macOS launchd, cron, and POSIX CLI.</summary>
public static class ScheduleTemplateBuilder
{
    private const string LaunchdPrefix = "com.decisionstudio.pipeline.";

    /// <summary>Quotes a value safely as a single-quoted POSIX shell literal.</summary>
    public static string ShLiteral(string value) => "'" + value.Replace("'", @"'\''") + "'";

    /// <summary>Quotes a value safely as a single-quoted PowerShell literal.</summary>
    public static string PsLiteral(string value) =>
        "'" + Regex.Replace(value, "['‘’‚‛]", "'$&") + "'";

    /// <summary>Quotes a native Windows command-line argument (doubling trailing backslashes before closing quote).</summary>
    public static string NativeWindowsArg(string value) =>
        "\"" + value + new string('\\', value.Length - value.TrimEnd('\\').Length) + "\"";

    /// <summary>Returns a collision-free, ASCII-safe reverse-DNS label for macOS launchd.</summary>
    public static string LaunchdLabel(string key)
    {
        var normalized = PipelineStore.ValidateAndNormalizeKey(key);
        var slug = Regex.Replace(normalized.Replace('/', '-'), @"[^A-Za-z0-9._-]+", "-").Trim('-', '.').ToLowerInvariant();
        if (slug.Length > 60) slug = slug[..60].TrimEnd('-', '.');
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(normalized.ToUpperInvariant())))[..8].ToLowerInvariant();
        return string.IsNullOrEmpty(slug)
            ? $"{LaunchdPrefix}{hash}"
            : $"{LaunchdPrefix}{slug}-{hash}";
    }

    public static string LaunchdPlistFileName(string key) => LaunchdLabel(key) + ".plist";

    public static string LaunchdPlistPath(string key) => $"~/Library/LaunchAgents/{LaunchdPlistFileName(key)}";

    /// <summary>Default POSIX relative Excel output path for manual CLI runs.</summary>
    public static string BuildPosixDefaultOutputPath(string key)
    {
        var normalized = PipelineStore.ValidateAndNormalizeKey(key);
        return $"./out/{normalized}.xlsx";
    }

    /// <summary>Builds a single-line POSIX shell command to run a saved pipeline once.</summary>
    public static string BuildPosixRunCommand(
        string key,
        string mode,
        bool allowAutoScripts,
        bool exactKey,
        string profilesDir,
        string pipelinesDir,
        string? cliExe,
        string? cliProject,
        string? cliDllPath = null,
        string? outputPath = null)
    {
        var normalized = PipelineStore.ValidateAndNormalizeKey(key);
        var normMode = NormalizeMode(mode);

        string invocation;
        if (!string.IsNullOrWhiteSpace(cliExe))
        {
            invocation = ShLiteral(cliExe);
        }
        else if (!string.IsNullOrWhiteSpace(cliDllPath))
        {
            invocation = $"dotnet {ShLiteral(cliDllPath)}";
        }
        else
        {
            invocation = $"dotnet run --project {ShLiteral(cliProject ?? "src/Decision.Cli")} --";
        }

        var parts = new List<string> { invocation, "pipeline-run" };
        if (normalized.StartsWith('-'))
        {
            parts.Add("--profile");
        }
        parts.Add(ShLiteral(normalized));
        parts.Add("--mode");
        parts.Add(normMode);
        if (exactKey)
        {
            parts.Add("--exact-key");
        }
        parts.Add("--profiles");
        parts.Add(ShLiteral(profilesDir));
        parts.Add("--pipelines");
        parts.Add(ShLiteral(pipelinesDir));
        if (allowAutoScripts)
        {
            parts.Add("--allow-scripts");
        }
        if (!string.IsNullOrWhiteSpace(outputPath))
        {
            parts.Add("--output");
            parts.Add(ShLiteral(outputPath));
        }

        return string.Join(' ', parts);
    }

    /// <summary>Builds the raw argv list for launchd <c>ProgramArguments</c> (no shell quoting).</summary>
    public static IReadOnlyList<string> BuildLaunchdProgramArguments(
        string key,
        string mode,
        bool allowAutoScripts,
        bool exactKey,
        string profilesDir,
        string pipelinesDir,
        string? cliExe,
        string? cliProject,
        string? cliDllPath = null,
        string? dotnetExe = null)
    {
        var normalized = PipelineStore.ValidateAndNormalizeKey(key);
        var normMode = NormalizeMode(mode);
        var args = new List<string>();

        if (!string.IsNullOrWhiteSpace(cliExe))
        {
            args.Add(cliExe);
        }
        else if (!string.IsNullOrWhiteSpace(cliDllPath))
        {
            args.Add(string.IsNullOrWhiteSpace(dotnetExe) ? "dotnet" : dotnetExe);
            args.Add(cliDllPath);
        }
        else
        {
            args.Add(string.IsNullOrWhiteSpace(dotnetExe) ? "dotnet" : dotnetExe);
            args.Add("run");
            args.Add("--project");
            args.Add(cliProject ?? "src/Decision.Cli");
            args.Add("--");
        }

        args.Add("pipeline-run");
        if (normalized.StartsWith('-'))
        {
            args.Add("--profile");
        }
        args.Add(normalized);
        args.Add("--mode");
        args.Add(normMode);
        if (exactKey)
        {
            args.Add("--exact-key");
        }
        args.Add("--profiles");
        args.Add(profilesDir);
        args.Add("--pipelines");
        args.Add(pipelinesDir);
        if (allowAutoScripts)
        {
            args.Add("--allow-scripts");
        }

        return args;
    }

    /// <summary>Generates a valid UTF-8 macOS launchd LaunchAgent property list (.plist).</summary>
    public static string BuildLaunchdPlist(
        string key,
        PipelineScheduleConfig schedule,
        string profilesDir,
        string pipelinesDir,
        string workingDirectory,
        string? cliExe,
        string? cliProject,
        string? cliDllPath = null,
        string? dotnetExe = null,
        LaunchdCalendarSchedule? calendarSchedule = null,
        string? standardOutPath = null,
        string? standardErrorPath = null)
    {
        ArgumentNullException.ThrowIfNull(schedule);
        var normalized = PipelineStore.ValidateAndNormalizeKey(key);

        if (calendarSchedule is null)
        {
            if (schedule.IntervalMinutes is < 1 or > 10080)
            {
                throw new ArgumentOutOfRangeException(nameof(schedule), "IntervalMinutes must be an integer from 1 to 10080.");
            }
        }
        else
        {
            if (calendarSchedule.Hour is < 0 or > 23)
            {
                throw new ArgumentOutOfRangeException(nameof(calendarSchedule), "Hour must be from 0 to 23.");
            }
            if (calendarSchedule.Minute is < 0 or > 59)
            {
                throw new ArgumentOutOfRangeException(nameof(calendarSchedule), "Minute must be from 0 to 59.");
            }
            if (calendarSchedule.Weekday is < 0 or > 7)
            {
                throw new ArgumentOutOfRangeException(nameof(calendarSchedule), "Weekday must be from 0 to 7.");
            }
        }

        var label = LaunchdLabel(normalized);
        var programArgs = BuildLaunchdProgramArguments(
            normalized,
            schedule.Mode,
            schedule.AllowAutoScripts,
            exactKey: true,
            profilesDir,
            pipelinesDir,
            cliExe,
            cliProject,
            cliDllPath,
            dotnetExe);

        var outLog = !string.IsNullOrWhiteSpace(standardOutPath)
            ? standardOutPath
            : DefaultLogPath(label, "out.log");
        var errLog = !string.IsNullOrWhiteSpace(standardErrorPath)
            ? standardErrorPath
            : DefaultLogPath(label, "err.log");

        var dictElements = new List<object>
        {
            new XElement("key", "Label"),
            new XElement("string", label),
            new XElement("key", "ProgramArguments"),
            new XElement("array", programArgs.Select(a => new XElement("string", a))),
            new XElement("key", "WorkingDirectory"),
            new XElement("string", workingDirectory)
        };

        if (calendarSchedule is null)
        {
            dictElements.Add(new XElement("key", "StartInterval"));
            dictElements.Add(new XElement("integer", (schedule.IntervalMinutes * 60).ToString(CultureInfo.InvariantCulture)));
        }
        else
        {
            var calDict = new List<object>();
            if (calendarSchedule.Weekday is int weekday)
            {
                calDict.Add(new XElement("key", "Weekday"));
                calDict.Add(new XElement("integer", weekday.ToString(CultureInfo.InvariantCulture)));
            }
            calDict.Add(new XElement("key", "Hour"));
            calDict.Add(new XElement("integer", calendarSchedule.Hour.ToString(CultureInfo.InvariantCulture)));
            calDict.Add(new XElement("key", "Minute"));
            calDict.Add(new XElement("integer", calendarSchedule.Minute.ToString(CultureInfo.InvariantCulture)));

            dictElements.Add(new XElement("key", "StartCalendarInterval"));
            dictElements.Add(new XElement("dict", calDict));
        }

        dictElements.Add(new XElement("key", "EnvironmentVariables"));
        dictElements.Add(new XElement("dict",
            new XElement("key", "PATH"),
            new XElement("string", DefaultLaunchdPath()),
            new XElement("key", "LANG"),
            new XElement("string", DefaultLaunchdLang())));
        dictElements.Add(new XElement("key", "StandardOutPath"));
        dictElements.Add(new XElement("string", outLog));
        dictElements.Add(new XElement("key", "StandardErrorPath"));
        dictElements.Add(new XElement("string", errLog));

        var doc = new XDocument(
            new XDeclaration("1.0", "UTF-8", null),
            new XDocumentType("plist", "-//Apple//DTD PLIST 1.0//EN", "http://www.apple.com/DTDs/PropertyList-1.0.dtd", null),
            new XElement("plist",
                new XAttribute("version", "1.0"),
                new XElement("dict", dictElements)));

        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(false),
            Indent = true,
            IndentChars = "  ",
            NewLineChars = "\n",
            OmitXmlDeclaration = false
        };
        using var ms = new MemoryStream();
        using (var writer = XmlWriter.Create(ms, settings))
        {
            doc.Save(writer);
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>Builds modern macOS launchctl load/unload commands for a LaunchAgent plist.</summary>
    public static string BuildLaunchctlInstructions(string label, string plistPath) =>
        $"# Install / reload\n" +
        $"mkdir -p ~/Library/LaunchAgents\n" +
        $"launchctl bootout gui/$(id -u)/{label} 2>/dev/null || true\n" +
        $"launchctl bootstrap gui/$(id -u) {plistPath}\n\n" +
        $"# Remove\n" +
        $"launchctl bootout gui/$(id -u)/{label}";

    /// <summary>
    /// Returns a crontab line when the interval maps cleanly onto standard cron syntax;
    /// otherwise returns null (e.g. arbitrary intervals like 45 or 90 minutes).
    /// </summary>
    public static string? BuildCronLine(string posixRunCommand, int? intervalMinutes)
    {
        if (intervalMinutes is null)
        {
            return $"0 9 * * * {posixRunCommand}";
        }
        var m = intervalMinutes.Value;
        if (m is < 1 or > 10080)
        {
            return null;
        }
        if (m == 1)
        {
            return $"* * * * * {posixRunCommand}";
        }
        if (m < 60 && 60 % m == 0)
        {
            return $"*/{m} * * * * {posixRunCommand}";
        }
        if (m == 60)
        {
            return $"0 * * * * {posixRunCommand}";
        }
        if (m < 1440 && m % 60 == 0 && 24 % (m / 60) == 0)
        {
            return $"0 */{m / 60} * * * {posixRunCommand}";
        }
        if (m == 1440)
        {
            return $"0 9 * * * {posixRunCommand}";
        }
        if (m == 10080)
        {
            return $"0 9 * * 1 {posixRunCommand}";
        }
        return null;
    }

    /// <summary>Builds the Windows PowerShell Register-ScheduledTask snippet.</summary>
    public static string BuildWindowsPowerShellSchedule(
        string key,
        string mode,
        bool allowAutoScripts,
        bool exactKey,
        string profilesDir,
        string pipelinesDir,
        string workingDirectory,
        string exe,
        string? cliDllPath,
        int? intervalMinutes)
    {
        var normalized = PipelineStore.ValidateAndNormalizeKey(key);
        var normMode = NormalizeMode(mode);
        var prefix = !string.IsNullOrWhiteSpace(cliDllPath)
            ? NativeWindowsArg(cliDllPath) + " "
            : "";
        var scriptFlag = allowAutoScripts ? " --allow-scripts" : string.Empty;
        var keyArg = (normalized.StartsWith('-') ? "--profile " : "") + NativeWindowsArg(normalized);
        var arguments = $"{prefix}pipeline-run {keyArg} --mode {normMode}{scriptFlag}" + (exactKey ? " --exact-key" : "") +
            $" --profiles {NativeWindowsArg(profilesDir)} --pipelines {NativeWindowsArg(pipelinesDir)}";
        var trigger = intervalMinutes is int interval
            ? $"-Once -At (Get-Date).AddMinutes({interval}) -RepetitionInterval (New-TimeSpan -Minutes {interval})"
            : "-Daily -At 09:00";
        return $"""
$action = New-ScheduledTaskAction -Execute {PsLiteral(exe)} -Argument {PsLiteral(arguments)} -WorkingDirectory {PsLiteral(workingDirectory)}
$trigger = New-ScheduledTaskTrigger {trigger}
$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Hours 24)
Register-ScheduledTask -TaskName {PsLiteral("DecisionStudio-" + normalized.Replace('/', '-'))} -Action $action -Trigger $trigger -Settings $settings -Description {PsLiteral("Decision Studio pipeline: " + normalized)}
""";
    }

    private static string NormalizeMode(string mode)
    {
        var norm = (mode ?? "mock").Trim().ToLowerInvariant();
        if (norm is not ("mock" or "live"))
        {
            throw new ArgumentException("Mode must be mock or live.", nameof(mode));
        }
        return norm;
    }

    private static string DefaultLaunchdPath()
    {
        var dirs = new List<string> { "/opt/homebrew/bin", "/usr/local/bin", "/usr/local/share/dotnet" };
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home) && home.StartsWith('/'))
        {
            dirs.Add($"{home.TrimEnd('/')}/.local/bin");
        }
        dirs.AddRange(["/usr/bin", "/bin", "/usr/sbin", "/sbin"]);
        return string.Join(':', dirs);
    }

    private static string DefaultLaunchdLang() =>
        CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.Equals("ja", StringComparison.OrdinalIgnoreCase)
            ? "ja_JP.UTF-8"
            : "en_US.UTF-8";

    private static string DefaultLogPath(string label, string suffix)
    {
        if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(home))
            {
                return $"{home.TrimEnd('/')}/Library/Logs/{label}.{suffix}";
            }
        }
        return $"/tmp/{label}.{suffix}";
    }
}
