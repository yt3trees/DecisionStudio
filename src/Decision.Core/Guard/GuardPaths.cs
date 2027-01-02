using System.Text.RegularExpressions;

namespace Decision.Core.Guard;

internal enum PathKind { Inside, WholeProject, Temp, Outside, Critical, Unknown }

/// <summary>Where a path written in a command points, judged from the text alone.</summary>
internal sealed class GuardPaths(string? project, string home)
{
    private readonly string? _project = Normalize(project);
    private readonly string _home = Normalize(home) ?? "~";

    private static readonly string[] SystemDirs =
        ["/etc", "/usr", "/bin", "/sbin", "/lib", "/var", "/boot", "/dev", "/opt", "/home", "/users", "/root", "/system", "/library", "/applications", "/private"];

    /// <summary>Canonicalizes macOS /private/{etc,tmp,var} aliases so /var and /private/var compare equal.</summary>
    private static string CanonicalizeMacPrivateAlias(string path)
    {
        if (path is "/private/etc" or "/private/tmp" or "/private/var") return path["/private".Length..];
        if (path.StartsWith("/private/etc/", StringComparison.Ordinal)
            || path.StartsWith("/private/tmp/", StringComparison.Ordinal)
            || path.StartsWith("/private/var/", StringComparison.Ordinal))
        {
            return path["/private".Length..];
        }
        return path;
    }

    /// <summary>Forward slashes, lower case, drive letters for Git Bash and WSL paths, "." and ".." resolved. Null when not absolute.</summary>
    public static string? Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        var p = path.Trim().Replace('\\', '/').ToLowerInvariant();
        p = Regex.Replace(p, "^//[?.]/", "");
        var drive = Regex.Match(p, "^(?:/mnt|/cygdrive)?/([a-z])(?=/|$)");
        if (drive.Success) p = drive.Groups[1].Value + ":" + p[drive.Length..];
        string root;
        if (Regex.IsMatch(p, "^[a-z]:($|/)")) { root = p[..2] + "/"; p = p[2..]; }
        else if (p.StartsWith("//", StringComparison.Ordinal)) { root = "//"; }
        else if (p.StartsWith('/')) { root = "/"; }
        else return null;

        var parts = new List<string>();
        foreach (var part in p.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".") continue;
            if (part == "..") { if (parts.Count > 0) parts.RemoveAt(parts.Count - 1); continue; }
            parts.Add(part);
        }

        return CanonicalizeMacPrivateAlias(root + string.Join('/', parts));
    }

    private static bool Under(string path, string folder) =>
        path.StartsWith(folder.EndsWith('/') ? folder : folder + "/", StringComparison.Ordinal);

    /// <summary>The absolute form of a path as typed, or null when it cannot be known from the text.</summary>
    public string? Resolve(string word, string? cwd)
    {
        var p = word.Trim().Replace('\\', '/');
        p = Regex.Replace(p, @"^(~|\$home|\$\{home\}|\$env:userprofile|\$env:home|%userprofile%|%homepath%)(?=/|$)", _ => _home, RegexOptions.IgnoreCase);
        p = Regex.Replace(p, @"^(\$env:te?mp|%te?mp%|\$tmpdir|\$\{tmpdir\})(?=/|$)", "/tmp", RegexOptions.IgnoreCase);
        p = Regex.Replace(p, @"^(\$pwd|\$\{pwd\}|%cd%)(?=/|$)", _ => cwd ?? "$pwd", RegexOptions.IgnoreCase);
        // Other variables, substitutions and "~name" could be anything.
        if (p.Contains('$') || p.Contains('`') || p.Contains('%') || p.StartsWith('~') && _home != "~") return null;
        if (p.Length == 0) return null;
        if (Normalize(p) is { } absolute) return absolute;
        if (Regex.IsMatch(p, "^[A-Za-z]:")) return null;
        return cwd is null ? null : Normalize(cwd.TrimEnd('/') + "/" + p);
    }

    public PathKind Classify(string word, string? cwd)
    {
        if (Regex.IsMatch(word, @"^(hk(lm|cu|cr|u|cc):|registry::|cert:)", RegexOptions.IgnoreCase)) return PathKind.Critical;
        // "dir/*" removes what is in dir, so dir is what counts. A bare "*" is everything here.
        var p = Regex.Replace(word.Trim().Replace('\\', '/'), @"(^|/)(\*|\*\.\*|\.\*|\*\*|\.\[!\.\]\*)(/(\*|\*\*))*/?$", "$1");
        if (p.Length == 0) p = ".";
        var path = Resolve(p, cwd);
        if (path is null) return PathKind.Unknown;
        // A wildcard further up can match more than the one folder that was meant.
        if (path.Split('/').Length <= 2 && path.Contains('*')) return PathKind.Critical;

        if (path is "/" || Regex.IsMatch(path, "^[a-z]:/$") || path == _home || Under(_home, path)) return PathKind.Critical;
        if (Regex.IsMatch(path, @"^[a-z]:/(windows|program files( \(x86\))?|programdata|users)(/|$)") && !IsUserPath(path)) return PathKind.Critical;
        if (Under(path, "/users") && !IsUserPath(path)) return PathKind.Critical;
        if (path is "/var/db" or "/var/root" || Under(path, "/var/db") || Under(path, "/var/root")) return PathKind.Critical;
        if (SystemDirs.Any(d => path == d || (d is "/etc" or "/usr" or "/bin" or "/sbin" or "/lib" or "/boot" or "/dev" or "/system" or "/library" or "/applications" && Under(path, d)))) return PathKind.Critical;

        if (_project is not null)
        {
            if (Under(_project, path)) return PathKind.Outside;
            var projectIsSafeRoot = _project != _home && !Regex.IsMatch(_project, "^([a-z]:/|/)$") && !Under(_home, _project);
            if (path == _project) return PathKind.WholeProject;
            if (projectIsSafeRoot && Under(path, _project))
            {
                return path[_project.Length..].Split('/').Contains(".git") ? PathKind.WholeProject : PathKind.Inside;
            }
        }

        if (Under(path, "/tmp") || Under(path, _home + "/appdata/local/temp")) return PathKind.Temp;
        return _project is null ? PathKind.Unknown : PathKind.Outside;
    }

    private bool IsUserPath(string path) => path == _home || Under(path, _home) || (_project is not null && (path == _project || Under(path, _project)));
}
