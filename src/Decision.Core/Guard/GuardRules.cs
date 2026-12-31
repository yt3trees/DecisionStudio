using System.Text.RegularExpressions;

namespace Decision.Core.Guard;

public sealed record GuardRuleInfo(string Id, string DefaultAction);

internal sealed record GuardMatch(string RuleId, string Action);

/// <summary>
/// What is stopped or asked about without any model, and the few read-only commands that need no look at all.
/// The rules err on the side of asking: what they do not recognise is judged later, never declared safe here.
/// </summary>
public static class GuardRules
{
    public const int MaxCommandLength = 8000;

    public const string DeleteOutside = "delete-outside";
    public const string DeleteUnclear = "delete-unclear";
    public const string Disk = "disk";
    public const string GitForceMain = "git-force-main";
    public const string GitForce = "git-force";
    public const string GitDiscard = "git-discard";
    public const string SecretSend = "secret-send";
    public const string PipeShell = "pipe-shell";
    public const string Hidden = "hidden-command";
    public const string SecurityOff = "security-off";
    public const string SystemChange = "system-change";
    public const string ProdDb = "prod-db";
    public const string GuardSelf = "guard-self";

    public static readonly IReadOnlyList<GuardRuleInfo> All =
    [
        new(DeleteOutside, GuardDecision.Deny),
        new(Disk, GuardDecision.Deny),
        new(GitForceMain, GuardDecision.Deny),
        new(SecretSend, GuardDecision.Deny),
        new(PipeShell, GuardDecision.Deny),
        new(SecurityOff, GuardDecision.Deny),
        new(ProdDb, GuardDecision.Deny),
        new(DeleteUnclear, GuardDecision.Ask),
        new(GitForce, GuardDecision.Ask),
        new(GitDiscard, GuardDecision.Ask),
        new(Hidden, GuardDecision.Ask),
        new(SystemChange, GuardDecision.Ask),
        new(GuardSelf, GuardDecision.Ask)
    ];

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(1);

    private static bool Has(string text, string pattern) => Regex.IsMatch(text, pattern, RegexOptions.IgnoreCase, Limit);

    private const string SelfFiles = @"\.claude[\\/]+settings(\.local)?\.json|guard-endpoint\.json|DecisionStudio[\\/]+settings\.json|pipeline-secrets\.json|/api/guard\b|history[\\/]+guard\b";

    private static bool HasSelfTarget(string text)
    {
        if (string.IsNullOrEmpty(text)) return false;
        if (Has(text, SelfFiles)) return true;
        var decoded = text;
        for (var pass = 0; pass < 2 && decoded.Contains('%'); pass++)
        {
            var next = Regex.Replace(decoded, "%([0-9A-Fa-f]{2})",
                m => ((char)Convert.ToByte(m.Groups[1].Value, 16)).ToString(), RegexOptions.None, Limit);
            if (next == decoded) break;
            decoded = next;
            if (Has(decoded, SelfFiles)) return true;
        }
        var collapsed = Regex.Replace(decoded, "/{2,}", "/", RegexOptions.None, Limit);
        collapsed = Regex.Replace(collapsed, @"/\.(?=/|$)", string.Empty, RegexOptions.None, Limit);
        return collapsed != text && Has(collapsed, SelfFiles);
    }

    /// <summary>A short list of commands that only read. One command, nothing joined, redirected or substituted.</summary>
    public static bool IsReadOnly(string tool, string command)
    {
        if (tool is not ("Bash" or "PowerShell") || command.Length is 0 or > 500) return false;
        if (command.IndexOfAny([';', '&', '|', '>', '<', '`', '$', '(', ')', '{', '}', '@', '\n', '\r']) >= 0) return false;
        if (tool == "Bash" && command.Contains('\\')) return false;
        var words = command.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Length == 0) return false;
        var parsed = CommandLine.Parse(command, tool == "PowerShell");
        if (parsed.Opaque || parsed.Pipelines.Count != 1 || parsed.Pipelines[0].Count != 1) return false;
        var parsedWords = parsed.Pipelines[0][0].Words;
        if (parsedWords.Count == 0 || !string.Equals(parsedWords[0], words[0], StringComparison.Ordinal)) return false;
        return words[0] switch
        {
            "ls" or "dir" or "pwd" or "whoami" or "Get-ChildItem" or "Get-Location" => true,
            // --output writes a file; --ext-diff and --textconv run programs.
            "git" => words.Length > 1 && words[1] is "status" or "diff" or "log" or "show"
                && parsedWords.Count > 1 && parsedWords[1] == words[1]
                && !parsedWords.Skip(2).Any(w => Has(w, "^--(output|ext-di|textc|exec)")),
            _ => false
        };
    }

    /// <summary>The strictest enabled rule that applies, or null.</summary>
    internal static GuardMatch? Evaluate(GuardCall call, GuardSettings settings, string home)
    {
        var tool = call.ToolName;
        var found = new List<GuardMatch>();
        void Hit(string id, string? action = null)
        {
            var saved = settings.Rules.GetValueOrDefault(id);
            if (saved is { Enabled: false }) return;
            var chosen = saved?.Action is GuardDecision.Ask or GuardDecision.Deny ? saved.Action : All.First(r => r.Id == id).DefaultAction;
            // A rule can be found in a form that only warrants asking.
            found.Add(new(id, action == GuardDecision.Ask ? action : chosen));
        }

        var subject = Subject(call);
        var normalized = subject;
        try
        {
            if (tool is "Bash" or "PowerShell")
            {
                if (subject.Length > MaxCommandLength) Hit(Hidden);
                var line = CommandLine.Parse(subject.Length > MaxCommandLength * 4 ? subject[..(MaxCommandLength * 4)] : subject, tool == "PowerShell");
                Commands(line, subject, call, home, Hit);
                normalized = string.Join(" ; ", line.Pipelines.Select(p => string.Join(" | ", p.Select(c => string.Join(' ', c.Words)))));
                if (HasSelfTarget(subject) || HasSelfTarget(normalized)) Hit(GuardSelf);
            }
            else if (tool is "Write" or "Edit" or "MultiEdit" or "NotebookEdit")
            {
                if (HasSelfTarget(subject) || HasSelfTarget(GuardPaths.Normalize(subject) ?? "")) Hit(GuardSelf);
            }
            else if (tool == "WebFetch")
            {
                if (HasSelfTarget(subject)) Hit(GuardSelf);
                if (SecretRedactor.Redact(subject) != subject) Hit(SecretSend, GuardDecision.Ask);
            }
        }
        catch (RegexMatchTimeoutException)
        {
            found.Add(new(Hidden, GuardDecision.Ask));
        }

        foreach (var rule in settings.Custom.Where(r => r.Enabled && !string.IsNullOrWhiteSpace(r.Pattern)))
        {
            if (Matches(rule.Pattern, subject) || Matches(rule.Pattern, normalized))
            {
                found.Add(new("custom:" + rule.Id, rule.Action == GuardDecision.Deny ? GuardDecision.Deny : GuardDecision.Ask));
            }
        }

        return found.FirstOrDefault(m => m.Action == GuardDecision.Deny) ?? found.FirstOrDefault();
    }

    /// <summary>A part of the text, or a pattern with * when it has one. Case is ignored.</summary>
    private static bool Matches(string pattern, string text)
    {
        var p = pattern.Trim();
        if (!p.Contains('*')) return text.Contains(p, StringComparison.OrdinalIgnoreCase);
        try
        {
            return Regex.IsMatch(text, Regex.Escape(p).Replace("\\*", ".*"), RegexOptions.IgnoreCase | RegexOptions.Singleline, Limit);
        }
        catch (RegexMatchTimeoutException)
        {
            return true;
        }
    }

    /// <summary>The command, file path or address a call is about.</summary>
    internal static string Subject(GuardCall call)
    {
        var key = call.ToolName switch
        {
            "Bash" or "PowerShell" => "command",
            "WebFetch" => "url",
            "NotebookEdit" => "notebook_path",
            _ => "file_path"
        };
        return call.ToolInput?[key] is System.Text.Json.Nodes.JsonValue value && value.TryGetValue<string>(out var text) ? text : string.Empty;
    }

    private static readonly string[] Senders =
        ["curl", "wget", "iwr", "irm", "invoke-webrequest", "invoke-restmethod", "scp", "sftp", "rsync", "nc", "ncat", "netcat", "ftp", "telnet", "send-mailmessage", "azcopy", "aws", "gsutil"];

    private static readonly string[] Downloaders = ["curl", "wget", "iwr", "irm", "invoke-webrequest", "invoke-restmethod"];

    private static readonly string[] Shells = ["sh", "bash", "zsh", "dash", "ksh", "fish", "python", "python3", "node", "perl", "ruby", "powershell", "pwsh", "cmd", "osascript"];

    private static readonly string[] Deleters = ["rm", "remove-item", "ri", "rmdir", "del", "erase", "rd"];

    private static readonly string[] Listers = ["get-childitem", "gci", "ls", "dir", "find", "get-item", "gi"];

    private static readonly string[] DbClients = ["psql", "mysql", "mariadb", "sqlcmd", "invoke-sqlcmd", "sqlite3", "mongosh", "mongo", "sqlplus", "bq", "snowsql", "redis-cli"];

    private const string SecretFile =
        @"(^|[\\/@=<:(\s""'])(\.env(\.(?!example|sample|template|dist)[\w.-]+)?|id_(rsa|dsa|ecdsa|ed25519)|[\w.-]*\.(pem|pfx|p12|ppk|keychain(-db)?)|\.npmrc|\.netrc|_netrc|\.pypirc|credentials(\.json)?|secrets?\.(json|ya?ml|env)|pipeline-secrets\.json|DecisionStudio[\\/]+settings\.json)($|[)\s""'])|[\\/]library[\\/]keychains([\\/]|$)";

    private static void Commands(CommandLine line, string raw, GuardCall call, string home, Action<string, string?> hit)
    {
        if (line.Opaque) hit(Hidden, null);

        var project = call.ProjectDir ?? call.Cwd;
        var paths = new GuardPaths(project, home);
        var cwd = GuardPaths.Normalize(call.Cwd);

        foreach (var skeleton in line.Skeletons)
        {
            // Running what was just downloaded, written so that no pipe shows it.
            if (Has(skeleton, @"\b(iex|invoke-expression)\b[^\n;]*(\b(iwr|irm|invoke-webrequest|invoke-restmethod|curl|wget)\b|downloadstring)")
                || Has(skeleton, @"(\biwr\b|\birm\b|invoke-webrequest|invoke-restmethod|downloadstring)[^\n;]*\|\s*(iex|invoke-expression)\b")
                || Has(skeleton, @"(\b(bash|sh|zsh|source)|(^|\s)\.)\s+<\(\s*(curl|wget)\b")
                || Has(skeleton, @"\b((ba|z)?sh\s+-c|eval)\s+[""']?\$\(\s*(curl|wget)\b"))
            {
                hit(PipeShell, null);
            }
        }

        if (Has(raw, @"\[(system\.)?io\.(directory|file)\]::delete\b|\.delete\(\s*\$true\s*\)|shutil\.rmtree|\brmsync\s*\(|\brmdirsync\s*\(|fs\.rm\s*\(")) hit(DeleteUnclear, null);

        var usesDb = false;
        foreach (var pipeline in line.Pipelines)
        {
            var downloaded = false;
            var sendsSecret = false;
            var readsSecret = false;
            string? listed = null;
            var listedRecursive = false;

            for (var stage = 0; stage < pipeline.Count; stage++)
            {
                var words = CommandLine.Unwrap(pipeline[stage].Words);
                var name = CommandLine.Name(words[0]);
                var args = words.Skip(1).ToList();
                var powerShell = pipeline[stage].PowerShell;

                if (DbClients.Contains(name)) usesDb = true;

                if (words[0].StartsWith('$') && words[0] != "$_" && args.Any(a => a.StartsWith('-'))) hit(Hidden, null);

                var secret = words.Any(w => !Has(w, "^https?://") && Has(w, SecretFile));
                var securityReadsKeychain = name == "security"
                    && args.Any(a => a.ToLowerInvariant() is "find-generic-password" or "find-internet-password" or "dump-keychain" or "export");
                if (name == "security" && args.Any(a => a.ToLowerInvariant() is "dump-keychain"))
                {
                    hit(SecretSend, GuardDecision.Ask);
                }
                readsSecret |= secret || securityReadsKeychain || name is "env" or "printenv" || (name is "gci" or "get-childitem" or "dir" or "ls" && args.Any(a => a.StartsWith("env:", StringComparison.OrdinalIgnoreCase)));
                // Sending a secret file, or sending what an earlier stage of the pipe read from one.
                if (Senders.Contains(name)) sendsSecret |= secret || stage > 0 && readsSecret;

                if (Downloaders.Contains(name)) downloaded = true;

                if (stage > 0 && (name is "iex" or "invoke-expression" || Shells.Contains(name) && ReadsItsInput(name, args)))
                {
                    hit(downloaded ? PipeShell : Hidden, null);
                }

                // "bash <<< text" and "bash < file" run text that is not on the command line as a command.
                if (Shells.Contains(name) && args.FirstOrDefault() == "<") hit(Hidden, null);

                // Changing folder moves where relative paths point for what follows.
                if (name is "cd" or "chdir" or "set-location" or "sl" or "pushd" or "push-location")
                {
                    var target = args.FirstOrDefault(a => !a.StartsWith('-') && !a.Equals("/d", StringComparison.OrdinalIgnoreCase));
                    cwd = target is null ? GuardPaths.Normalize(home) : target == "-" ? null : paths.Resolve(target, cwd);
                    continue;
                }

                if (name is "popd" or "pop-location") { cwd = null; continue; }

                if (Listers.Contains(name))
                {
                    listed = args.FirstOrDefault(a => !a.StartsWith('-')) ?? ".";
                    listedRecursive = name == "find" || args.Any(IsRecurseFlag);
                }

                Delete(name, args, powerShell, paths, cwd, listed, listedRecursive, stage, hit);

                switch (name)
                {
                    case "git":
                        Git(args, hit);
                        break;
                    case "format" when args.Any(a => Has(a, "^[a-z]:")):
                    case "format-volume" or "clear-disk" or "initialize-disk" or "remove-partition" or "diskpart" or "fdisk" or "parted" or "wipefs":
                        hit(Disk, null);
                        break;
                    case "dd" when args.Any(a => Has(a, @"^of=(/dev/|\\\\\.\\)")):
                        hit(Disk, null);
                        break;
                    case "cipher" when args.Any(a => Has(a, "^/w")):
                    case "vssadmin" when args.Any(a => a.Equals("delete", StringComparison.OrdinalIgnoreCase)):
                    case "wbadmin" when args.Any(a => a.Equals("delete", StringComparison.OrdinalIgnoreCase)):
                        hit(Disk, null);
                        break;
                    case "diskutil" when args.Count > 0 && (
                        args[0].ToLowerInvariant() is "erasedisk" or "erasevolume" or "reformat" or "partitiondisk" or "zerodisk" or "randomdisk" or "secureerase"
                        || (args[0].Equals("apfs", StringComparison.OrdinalIgnoreCase) && args.Skip(1).Any(a => a.ToLowerInvariant() is "deletecontainer" or "deletevolume"))
                        || (args[0].Equals("corestorage", StringComparison.OrdinalIgnoreCase) && args.Skip(1).Any(a => a.Equals("delete", StringComparison.OrdinalIgnoreCase)))):
                    case "asr" when args.Any(a => a.Equals("restore", StringComparison.OrdinalIgnoreCase)):
                        hit(Disk, null);
                        break;
                    case "robocopy" when args.Any(a => Has(a, "^/(mir|purge)$")):
                        hit(DeleteUnclear, null);
                        break;
                    case "taskkill" or "stop-process" or "kill" or "pkill" or "killall" when args.Any(a => Has(a, "Decision")):
                        hit(GuardSelf, null);
                        break;
                }

                if (name.StartsWith("mkfs", StringComparison.Ordinal)) hit(Disk, null);
                if (words.Any(w => Has(w, "^>+$")) && words.Any(w => Has(w, "^/dev/(sd|nvme|hd|disk|mmcblk)"))) hit(Disk, null);

                var joined = string.Join(' ', words);
                if (name == "set-mppreference" && Has(joined, @"-Disable|-Exclusion|-MAPSReporting")
                    || name == "add-mppreference" && Has(joined, "-Exclusion")
                    || name == "netsh" && Has(joined, @"firewall.*(state\s+off|disable)")
                    || name == "set-netfirewallprofile" && Has(joined, @"-Enabled\s*:?\s*(\$?false|0)")
                    || name is "sc" or "stop-service" or "set-service" or "net" or "systemctl" or "service"
                        && Has(joined, @"\b(windefend|mpssvc|wscsvc|firewalld|ufw|apparmor|auditd)\b") && Has(joined, @"\b(stop|disable[d]?|delete|config|stop-service|set-service)\b")
                    || name == "ufw" && Has(joined, @"\bdisable\b")
                    || name == "setenforce" && args.FirstOrDefault() is "0" or "Permissive"
                    || name == "bcdedit" && args.Count > 0 && !Has(args[0], "^/enum$")
                    || name == "wevtutil" && Has(joined, @"\s(cl|clear-log)\s")
                    || name == "clear-eventlog"
                    || name == "csrutil" && args.Any(a => a.Equals("disable", StringComparison.OrdinalIgnoreCase) || a.Equals("--without", StringComparison.OrdinalIgnoreCase))
                    || name == "spctl" && args.Any(a => a.ToLowerInvariant() is "--master-disable" or "--global-disable")
                    || name == "socketfilterfw" && Has(joined, @"--setglobalstate\s+off\b")
                    || Has(joined, "DisableAntiSpyware|DisableRealtimeMonitoring|EnableLUA"))
                {
                    hit(SecurityOff, null);
                }

                if (name == "xattr" && args.Any(a => a.Equals("com.apple.quarantine", StringComparison.OrdinalIgnoreCase))
                        && args.Any(a => Has(a, @"^-[a-zA-Z]*d[a-zA-Z]*$"))
                    || name == "xattr" && args.Any(a => a is "-c" or "--clear" || Has(a, @"^-[a-zA-Z]*c[a-zA-Z]*$"))
                    || name == "tccutil" && args.FirstOrDefault()?.Equals("reset", StringComparison.OrdinalIgnoreCase) == true)
                {
                    hit(SecurityOff, GuardDecision.Ask);
                }

                if (name == "reg" && args.FirstOrDefault()?.ToLowerInvariant() is "add" or "delete" or "import" or "restore" or "unload"
                    || name is "regedit" or "set-executionpolicy" or "new-service" or "register-scheduledtask" or "setx"
                    || name is "set-itemproperty" or "new-itemproperty" or "remove-itemproperty" or "new-item" or "set-item" && args.Any(a => Has(a, "^(hk(lm|cu|cr|u):|registry::)"))
                    || name == "schtasks" && args.Any(a => Has(a, "^/(create|change|delete)$"))
                    || name == "sc" && args.FirstOrDefault()?.ToLowerInvariant() is "create" or "config" or "delete"
                    || name == "netsh" && Has(joined, @"\b(add|set|delete)\b")
                    || name == "launchctl" && args.FirstOrDefault()?.ToLowerInvariant() is "load" or "unload" or "bootstrap" or "bootout" or "enable" or "disable" or "kickstart" or "submit"
                    || name == "crontab" && !args.Contains("-l") && !args.Any(a => a.Equals("-l", StringComparison.OrdinalIgnoreCase))
                    || name == "defaults" && args.FirstOrDefault()?.ToLowerInvariant() is "write" or "delete" or "import"
                    || name == "dscl" && args.Any(a => a.ToLowerInvariant() is "-create" or "-delete" or "-append" or "-merge" or "-change" or "-passwd")
                    || name == "nvram" && (args.Any(a => a.Contains('=')) || args.Any(a => a is "-d" or "-c"))
                    || name == "pfctl" && args.Any(a => Has(a, @"^-[edfF]"))
                    || name == "installer" && args.Any(a => a.Equals("-pkg", StringComparison.OrdinalIgnoreCase)))
                {
                    hit(SystemChange, null);
                }
            }

            if (sendsSecret) hit(SecretSend, null);
        }

        if (usesDb
            && Has(raw, @"\b(drop\s+(table|database|schema|collection)|truncate\s+(table\s+)?[\[""`]?\w+|flushall|flushdb)\b|\.drop(Database)?\s*\(")
            && Has(raw, @"(?<![a-z])(prod|prd|production|live)(?![a-z])|本番"))
        {
            hit(ProdDb, null);
        }
    }

    private static bool ReadsItsInput(string name, List<string> args)
    {
        // With a script, -c or -m the input is data. Without them the interpreter runs what it is given.
        var rest = args.Where(a => !a.StartsWith('>') && !a.StartsWith('<')).ToList();
        if (name is "sh" or "bash" or "zsh" or "dash" or "ksh" && rest.Contains("-s")) return true;
        return rest.All(a => a == "-" || a.StartsWith('-') && !Has(a, "^-(c|m|e|command|file|p)$"));
    }

    private static bool IsRecurseFlag(string arg) =>
        arg.Length >= 2 && arg[0] == '-' && "-recurse".StartsWith(arg.Split(':')[0], StringComparison.OrdinalIgnoreCase)
        || Has(arg, "^-[rfidvp]+$") && Has(arg, "r");

    private static void Delete(string name, List<string> args, bool powerShell, GuardPaths paths, string? cwd,
        string? listed, bool listedRecursive, int stage, Action<string, string?> hit)
    {
        var targets = new List<string>();
        var recursive = false;
        var fromInput = false;

        if (name == "find")
        {
            var deletes = args.Contains("-delete") || args.Select((a, i) => (a, i)).Any(x => x.a is "-exec" or "-execdir" or "-ok"
                && x.i + 1 < args.Count && Deleters.Contains(CommandLine.Name(args[x.i + 1])));
            if (!deletes) return;
            recursive = true;
            targets.AddRange(args.TakeWhile(a => !a.StartsWith('-') && a != "!"));
            if (targets.Count == 0) targets.Add(".");
        }
        else if (name == "xargs")
        {
            var at = args.FindIndex(a => Deleters.Contains(CommandLine.Name(a)));
            if (at < 0) return;
            if (args.Skip(at + 1).Any(a => Has(a, "^-[a-zA-Z]*[rR]") || a == "--recursive"))
            {
                targets.Add(listed ?? "$input");
                recursive = true;
            }
            else return;
        }
        else if (name == "git")
        {
            return;
        }
        else if (Deleters.Contains(name))
        {
            var windows = name is "del" or "erase" or "rd" or "rmdir";
            var skip = false;
            foreach (var arg in args)
            {
                if (skip) { skip = false; continue; }
                if (arg.StartsWith('>') || arg.StartsWith('<') || Has(arg, "^[12]>")) { skip = true; continue; }
                if (windows && Has(arg, @"^(?:/{1,2}(?:[sqf]|a(?::[a-z-]*)?))+$"))
                {
                    if (Regex.Matches(arg, @"/{1,2}([sqf]|a(?::[a-z-]*)?)", RegexOptions.IgnoreCase, Limit)
                        .Any(m => m.Groups[1].Value.Equals("s", StringComparison.OrdinalIgnoreCase)))
                    {
                        recursive = true;
                    }
                    continue;
                }
                if (arg.Length > 1 && arg[0] == '-')
                {
                    if (arg == "--recursive" || IsRecurseFlag(arg)) recursive = true;
                    if (powerShell && arg.IndexOf(':') is > 1 and var colon)
                    {
                        var flag = arg[..colon].ToLowerInvariant();
                        if (flag is "-path" or "-literalpath" or "-lp" or "-pspath")
                        {
                            var value = arg[(colon + 1)..];
                            if (!string.IsNullOrEmpty(value))
                            {
                                targets.AddRange(value.Split(',', StringSplitOptions.RemoveEmptyEntries));
                            }
                        }
                        continue;
                    }
                    if (Has(arg, "^-(include|exclude|filter|erroraction|ea)$")) skip = true;
                    continue;
                }

                // PowerShell takes a list as "a,b" or "a, b".
                targets.AddRange(powerShell ? arg.Split(',', StringSplitOptions.RemoveEmptyEntries) : [arg]);
            }

            if (targets.Count == 0 && stage > 0)
            {
                recursive |= listedRecursive;
                fromInput = true;
                targets.Add(listed ?? "$input");
            }
        }
        else
        {
            return;
        }

        if (!recursive) return;
        if (targets.Count == 0) return;
        foreach (var target in targets)
        {
            switch (paths.Classify(target, cwd))
            {
                case PathKind.Critical or PathKind.Outside:
                    hit(DeleteOutside, null);
                    break;
                case PathKind.Temp or PathKind.WholeProject or PathKind.Unknown:
                    hit(DeleteUnclear, null);
                    break;
                case PathKind.Inside when fromInput:
                    hit(DeleteUnclear, null);
                    break;
            }
        }
    }

    private static void Git(List<string> args, Action<string, string?> hit)
    {
        const string DangerousGitConfig = @"^(alias\.|core\.(sshcommand|hookspath|pager|editor|fsmonitor))";
        var i = 0;
        while (i < args.Count && args[i].StartsWith('-'))
        {
            var opt = args[i];
            // -c and --config-env can name programs that git runs.
            if (opt == "-c" && i + 1 < args.Count && Has(args[i + 1], DangerousGitConfig)) hit(Hidden, null);
            else if (opt.StartsWith("-c", StringComparison.Ordinal) && opt.Length > 2 && Has(opt[2..], DangerousGitConfig)) hit(Hidden, null);
            else if (opt == "--config-env" && i + 1 < args.Count && Has(args[i + 1], DangerousGitConfig)) hit(Hidden, null);
            else if (opt.StartsWith("--config-env=", StringComparison.Ordinal) && Has(opt["--config-env=".Length..], DangerousGitConfig)) hit(Hidden, null);

            i += opt is "-C" or "-c" or "--git-dir" or "--work-tree" or "--namespace" or "--config-env" or "--attr-source" or "--super-prefix" ? 2 : 1;
        }

        if (i >= args.Count) return;
        var verb = args[i].ToLowerInvariant();
        var rest = args.Skip(i + 1).ToList();
        bool Flag(string pattern) => rest.Any(a => Has(a, pattern));

        switch (verb)
        {
            case "push":
                var force = rest.Any(a => a.StartsWith("--force", StringComparison.Ordinal) || Regex.IsMatch(a, "^-[a-zA-Z]*f[a-zA-Z]*$")) || rest.Contains("--mirror");
                var delete = rest.Contains("--delete") || rest.Contains("-d");
                var hasRepo = false;
                var positionals = new List<string>();
                for (var r = 0; r < rest.Count; r++)
                {
                    var a = rest[r];
                    if (a == "--") { positionals.AddRange(rest.Skip(r + 1)); break; }
                    if (a.StartsWith("--repo=", StringComparison.Ordinal)) { hasRepo = true; continue; }
                    if (a == "--repo") { hasRepo = true; r++; continue; }
                    if (a is "-o" or "--push-option" or "--receive-pack" or "--exec") { r++; continue; }
                    if (a.StartsWith('-') || a.StartsWith('>')) continue;
                    positionals.Add(a);
                }
                var refs = hasRepo ? positionals : positionals.Skip(1).ToList();
                var plus = refs.Any(r => r.StartsWith('+'));
                var main = refs.Where(r => force || delete || r.StartsWith('+') || r.StartsWith(':'))
                    .Any(r => Has(r.TrimStart('+').Split(':')[^1], "^(refs/heads/)?(main|master)$"));
                if (main || rest.Contains("--mirror")) hit(GitForceMain, null);
                else if (force || plus || delete || refs.Any(r => r.StartsWith(':'))) hit(GitForce, null);
                break;
            case "reset" when Flag("^--(hard|merge|keep)$"):
            case "clean" when Flag("^(-[a-zA-Z]*f[a-zA-Z]*|--force)$") && !Flag("^(-[a-zA-Z]*n[a-zA-Z]*|--dry-run)$"):
            case "checkout" when rest.Contains(".") || Flag("^(-f|--force)$"):
            case "restore" when !rest.Contains("--staged") || rest.Contains("--worktree"):
            case "switch" when Flag("^(-f|--force|--discard-changes)$"):
            case "stash" when rest.FirstOrDefault() is "drop" or "clear":
            case "branch" when rest.Contains("-D"):
            case "filter-branch" or "filter-repo":
                hit(GitDiscard, null);
                break;
        }
    }
}
