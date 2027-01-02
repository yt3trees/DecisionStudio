using System.Security.Cryptography;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Decision.Core.Storage;
using Decision.Core.Work;

namespace Decision.Core.Chat;

/// <summary>
/// Which local files the in-app chat may read and propose to write.
/// - Read: the workspace roots (profiles, pipelines, samples, connectors, except .git / bin / obj / node_modules),
///   chat attachments, and paths the user wrote in this chat. Links / junctions are not followed.
/// - Write (only after the user approves a diff in the GUI): the workspace roots (profiles, pipelines, samples, connectors).
///   A path outside them is writable only when the user wrote that path in this chat, and only with an extra
///   confirmation. Attachments, .git, links / junctions and the dedicated profile / test / pipeline JSON files are never written here.
/// </summary>
public sealed class ChatFileScope
{
    private static readonly StringComparison PathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
    private static readonly string[] HiddenSegments = [".git", "bin", "obj", "node_modules", ".vs"];
    private static readonly string[] ReservedSuffixes = [".decision.json", ".tests.json", ".pipeline.json"];
    private static readonly string[] BlockedWriteExtensions = [".exe", ".dll", ".com", ".msi", ".scr", ".sys", ".lnk"];

    public string BaseDirectory { get; }
    public IReadOnlyList<string> WorkspaceRoots { get; }
    public string? AttachmentsDirectory { get; }
    public IReadOnlyList<string> MentionedPaths { get; }

    private ChatFileScope(string baseDirectory, IReadOnlyList<string> workspaceRoots, string? attachmentsDirectory, IReadOnlyList<string> mentioned)
    {
        BaseDirectory = baseDirectory;
        WorkspaceRoots = workspaceRoots;
        AttachmentsDirectory = attachmentsDirectory;
        MentionedPaths = mentioned;
    }

    public static ChatFileScope Create(string profilesDir, string? pipelinesDir, string? attachmentsDir, IEnumerable<string>? mentionedPaths = null)
    {
        var profiles = Normalize(profilesDir);
        var baseDir = Path.GetDirectoryName(profiles) is { Length: > 0 } parent ? parent : profiles;
        var roots = new List<string> { profiles };
        if (!string.IsNullOrWhiteSpace(pipelinesDir)) roots.Add(Normalize(pipelinesDir));
        // Writable roots are named folders only, so a profiles folder under a drive root never makes the whole drive writable.
        roots.Add(Normalize(Path.Combine(baseDir, "samples")));
        // Custom connectors (connectors/<id>/connector.json and its script) are written through the same reviewed diff.
        roots.Add(Normalize(Path.Combine(baseDir, Connectors.ConnectorCatalog.FolderName)));
        var mentioned = (mentionedPaths ?? [])
            .Where(p => !string.IsNullOrWhiteSpace(p) && Path.IsPathFullyQualified(p))
            .Select(Normalize)
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToList();
        return new ChatFileScope(baseDir, roots.Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToList(),
            string.IsNullOrWhiteSpace(attachmentsDir) ? null : Normalize(attachmentsDir), mentioned);
    }

    public static string Normalize(string path) =>
        Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) is { Length: > 0 } p && !p.EndsWith(':') ? p : Path.GetFullPath(path);

    /// <summary>Absolute paths stay as they are; relative ones are taken from the folder that holds profiles (e.g. samples/x.csv).</summary>
    public string Resolve(string path)
    {
        var p = path.Trim().Trim('"', '\'');
        if (CrossPlatformPath.IsAnyRootedPath(p))
        {
            return CrossPlatformPath.IsForeignWindowsRooted(p) ? p : Normalize(p);
        }

        var relative = CrossPlatformPath.NormalizeSeparatorsForOs(p).Replace('/', Path.DirectorySeparatorChar);
        return Normalize(Path.Combine(BaseDirectory, relative));
    }

    public static bool IsUnder(string fullPath, string root) =>
        fullPath.Equals(root, PathComparison)
        || fullPath.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, PathComparison);

    /// <summary>Path relative to the base folder (forward slashes) when it is inside it, otherwise the full path.</summary>
    public string Display(string fullPath) =>
        IsUnder(fullPath, BaseDirectory) && !fullPath.Equals(BaseDirectory, PathComparison)
            ? Path.GetRelativePath(BaseDirectory, fullPath).Replace('\\', '/')
            : fullPath;

    internal bool IsMentioned(string fullPath) => FindMentionedRoot(fullPath) is not null;

    private string? FindMentionedRoot(string fullPath) =>
        MentionedPaths.FirstOrDefault(m => fullPath.Equals(m, PathComparison) || (Directory.Exists(m) && IsUnder(fullPath, m)));

    private bool HasHiddenSegment(string fullPath, string root)
    {
        var rel = Path.GetRelativePath(root, fullPath);
        return rel.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            .Any(s => HiddenSegments.Contains(s.TrimEnd('.', ' '), StringComparer.OrdinalIgnoreCase));
    }

    public bool IsBaseDirectory(string fullPath) => fullPath.Equals(BaseDirectory, PathComparison);

    public bool IsInWorkspace(string fullPath) =>
        WorkspaceRoots.Any(r => IsUnder(fullPath, r) && !HasHiddenSegment(fullPath, r));

    /// <summary>Null when the chat may read the path; otherwise why not.</summary>
    public string? CheckRead(string fullPath, string? rawPath = null)
    {
        string? allowedRoot = null;
        if (AttachmentsDirectory is not null && IsUnder(fullPath, AttachmentsDirectory))
        {
            if (HasHiddenSegment(fullPath, AttachmentsDirectory))
                return "This folder (.git, bin, obj, node_modules) is not readable from the chat.";
            allowedRoot = AttachmentsDirectory;
        }
        else if (FindMentionedRoot(fullPath) is { } mentionedRoot)
        {
            allowedRoot = mentionedRoot;
        }
        else if (WorkspaceRoots.FirstOrDefault(r => IsUnder(fullPath, r)) is { } workspaceRoot)
        {
            if (HasHiddenSegment(fullPath, workspaceRoot))
                return "This folder (.git, bin, obj, node_modules) is not readable from the chat.";
            allowedRoot = workspaceRoot;
        }
        else
        {
            return "The chat can read the workspace (profiles, pipelines, samples, connectors), chat attachments, and paths the user wrote in this chat. Ask the user to attach the file or write its full path.";
        }

        if (ContainsLinkFromRoot(fullPath, allowedRoot) || ContainsLinkInRawTraversal(rawPath, allowedRoot))
            return "Cannot follow links in chat.";
        return null;
    }

    /// <summary>Checks a write target. Returns (error, outside): outside means it needs the user's extra confirmation.</summary>
    public (string? Error, bool Outside) CheckWrite(string fullPath, string? rawPath = null)
    {
        var name = Path.GetFileName(fullPath);
        if (string.IsNullOrEmpty(name)) return ("A file name is required.", false);
        // "x.decision.json::$DATA" or "note.txt:hidden" name an NTFS stream: the first writes the file itself under a
        // name the checks below do not recognise, the second hides data the diff review never shows.
        var root = Path.GetPathRoot(fullPath) ?? string.Empty;
        if (fullPath.AsSpan(root.Length).Contains(':'))
            return ("File names cannot contain ':' (alternate data streams are not writable from the chat).", false);
        var effectiveName = name.TrimEnd('.', ' ');
        if (string.IsNullOrEmpty(effectiveName)) return ("A file name is required.", false);
        if (ReservedSuffixes.Any(s => effectiveName.EndsWith(s, StringComparison.OrdinalIgnoreCase)))
            return ("Profiles, unit tests and pipelines are edited with propose_decision_profile / propose_decision_pipeline, not as files.", false);
        if (BlockedWriteExtensions.Contains(Path.GetExtension(effectiveName), StringComparer.OrdinalIgnoreCase))
            return ($"Files of type {Path.GetExtension(effectiveName)} cannot be written from the chat.", false);
        if (Directory.Exists(fullPath)) return ("The target is a folder; give a file path.", false);
        if (AttachmentsDirectory is not null && IsUnder(fullPath, AttachmentsDirectory))
            return ("Attachments are read-only. Place the file in the workspace (e.g. samples/ or profiles/<folder>/).", false);
        var segs = fullPath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (segs.Any(s => s.TrimEnd('.', ' ').Equals(".git", StringComparison.OrdinalIgnoreCase))) return ("Files under .git cannot be written.", false);
        if (WorkspaceRoots.FirstOrDefault(r => IsUnder(fullPath, r) && !HasHiddenSegment(fullPath, r)) is { } workspaceRoot)
        {
            if (ContainsLinkFromRoot(fullPath, workspaceRoot) || ContainsLinkInRawTraversal(rawPath, workspaceRoot))
                return ("Cannot follow links in chat.", false);
            return (null, false);
        }
        if (FindMentionedRoot(fullPath) is { } mentionedRoot)
        {
            if (ContainsLinkFromRoot(fullPath, mentionedRoot) || ContainsLinkInRawTraversal(rawPath, mentionedRoot))
                return ("Cannot follow links in chat.", false);
            return (null, true);
        }
        var roots = string.Join(", ", WorkspaceRoots.Select(Display));
        return ($"Outside the writable workspace ({roots}). Write there, or ask the user to write the target path in the chat first.", false);
    }

    private static bool ContainsLinkFromRoot(string fullPath, string allowedRoot)
    {
        var current = Normalize(fullPath);
        var stopAt = Normalize(allowedRoot);
        while (true)
        {
            if (IsSymlinkOrJunction(current)) return true;
            if (current.Equals(stopAt, PathComparison)) break;
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || parent.Equals(current, PathComparison)) break;
            current = Normalize(parent);
            if (!IsUnder(current, stopAt)) break;
        }
        return false;
    }

    private bool ContainsLinkInRawTraversal(string? rawPath, string allowedRoot)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return false;
        var trimmed = rawPath.Trim().Trim('"', '\'');
        var normalizedRaw = CrossPlatformPath.IsForeignWindowsRooted(trimmed)
            ? trimmed
            : CrossPlatformPath.NormalizeSeparatorsForOs(trimmed);
        var parts = normalizedRaw.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        if (!parts.Any(p => p == "..")) return false;
        var current = Path.IsPathFullyQualified(trimmed)
            ? (Path.GetPathRoot(trimmed) ?? Path.DirectorySeparatorChar.ToString())
            : BaseDirectory;
        var stopAt = Normalize(allowedRoot);
        foreach (var part in parts)
        {
            if (part == ".") continue;
            if (part == "..")
            {
                var check = Normalize(current);
                if ((IsUnder(check, stopAt) || IsUnder(check, BaseDirectory)) && IsSymlinkOrJunction(check))
                    return true;
                current = Path.GetFullPath(Path.Combine(current, ".."));
                continue;
            }
            current = Path.Combine(current, part);
            var normalized = Normalize(current);
            if ((IsUnder(normalized, stopAt) || IsUnder(normalized, BaseDirectory)) && IsSymlinkOrJunction(normalized))
                return true;
        }
        return false;
    }

    internal static bool IsSymlinkOrJunction(string path)
    {
        try
        {
            var fileInfo = new FileInfo(path);
            if (fileInfo.LinkTarget is not null) return true;
            var dirInfo = new DirectoryInfo(path);
            if (dirInfo.LinkTarget is not null) return true;
            if (fileInfo.Exists || dirInfo.Exists)
            {
                var attrs = File.GetAttributes(path);
                if (attrs.HasFlag(FileAttributes.ReparsePoint))
                {
                    if (!OperatingSystem.IsWindows()) return true;
                    if (attrs.HasFlag(FileAttributes.Directory)) return true;
                    if (fileInfo.ResolveLinkTarget(returnFinalTarget: true) is not null) return true;
                }
            }
            return false;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return false;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return true;
        }
    }

    private static readonly Regex QuotedPath = new("[\"'`「『]((?:[A-Za-z]:[\\\\/]|\\\\\\\\|/(?=[^/\\s\"'`」』\\r\\n]))[^\"'`」』\\r\\n]+)[\"'`」』]", RegexOptions.Compiled);
    private static readonly Regex BarePath = new("(?<![\\w/\\\\:])((?:[A-Za-z]:[\\\\/]|\\\\\\\\[^\\s\\\\/]+[\\\\/]|/(?:[^/\\s\"'`<>|*?「」『』（）()、。，,]+/)+)[^\\s\"'`<>|*?「」『』（）()、。，,]*)", RegexOptions.Compiled);

    /// <summary>
    /// Absolute Windows, UNC, or POSIX paths the user wrote in a message. Unquoted paths end at whitespace; when such a path
    /// runs into Japanese text ("C:\data\a.xlsxを読んで" or "/Users/you/a.xlsxを読んで"), the longest existing prefix is used,
    /// else it is cut at the first non-ASCII character after the last separator's extension.
    /// </summary>
    public static IReadOnlyList<string> ExtractPaths(string? text)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(text)) return result;
        foreach (Match m in QuotedPath.Matches(text)) result.Add(m.Groups[1].Value.Trim());
        var masked = QuotedPath.Replace(text, mm => new string(' ', mm.Length));
        foreach (Match m in BarePath.Matches(masked))
        {
            var candidate = m.Groups[1].Value.TrimEnd('.', ':', ';', '!', '?', '）', ')');
            if (candidate.Length < 4) continue;
            result.Add(TrimToExisting(candidate));
        }
        return result.Where(p => { try { return CrossPlatformPath.IsAnyRootedPath(p); } catch { return false; } })
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal).ToList();
    }

    private static string TrimToExisting(string candidate)
    {
        try
        {
            if (File.Exists(candidate) || Directory.Exists(candidate)) return candidate;
            for (var len = candidate.Length - 1; len >= 3; len--)
            {
                if (candidate[len - 1] is '\\' or '/') continue;
                var prefix = candidate[..len];
                if (prefix.All(c => c < 128) && !candidate[len..].Any(c => c >= 128)) break;
                if (File.Exists(prefix)) return prefix;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        var lastSep = Math.Max(candidate.LastIndexOf('\\'), candidate.LastIndexOf('/'));
        var cut = candidate.Skip(lastSep + 1).Select((c, i) => (c, i)).FirstOrDefault(x => x.c >= 128 && candidate[..(lastSep + 1 + x.i)].Contains('.'));
        return cut.c != default ? candidate[..(lastSep + 1 + cut.i)] : candidate;
    }
}

public sealed class ChatFileTextEdit
{
    [JsonPropertyName("oldText")] public string OldText { get; set; } = string.Empty;
    [JsonPropertyName("newText")] public string NewText { get; set; } = string.Empty;
}

/// <summary>A proposed file change: exactly one of content (whole new text), edits (replacements) or copyFrom (place a file).</summary>
public sealed class ChatFileEditRequest
{
    [JsonPropertyName("chatId")] public string? ChatId { get; set; }
    [JsonPropertyName("path")] public string Path { get; set; } = string.Empty;
    [JsonPropertyName("content")] public string? Content { get; set; }
    [JsonPropertyName("edits")] public List<ChatFileTextEdit>? Edits { get; set; }
    [JsonPropertyName("copyFrom")] public string? CopyFrom { get; set; }
    /// <summary>SHA-256 of the file the user reviewed; "" when the user reviewed a new file. Required to overwrite.</summary>
    [JsonPropertyName("expectedSha256")] public string? ExpectedSha256 { get; set; }
    /// <summary>The user ticked "write outside the workspace" in the review dialog.</summary>
    [JsonPropertyName("confirmOutside")] public bool ConfirmOutside { get; set; }
}

public sealed class ChatFilePlan
{
    [JsonPropertyName("path")] public string Path { get; set; } = string.Empty;
    [JsonPropertyName("displayPath")] public string DisplayPath { get; set; } = string.Empty;
    [JsonPropertyName("mode")] public string Mode { get; set; } = "content";
    [JsonPropertyName("exists")] public bool Exists { get; set; }
    [JsonPropertyName("outside")] public bool Outside { get; set; }
    [JsonPropertyName("binary")] public bool Binary { get; set; }
    [JsonPropertyName("copyFrom")] public string? CopyFrom { get; set; }
    [JsonPropertyName("before")] public string? Before { get; set; }
    [JsonPropertyName("after")] public string? After { get; set; }
    [JsonPropertyName("beforeSize")] public long? BeforeSize { get; set; }
    [JsonPropertyName("afterSize")] public long? AfterSize { get; set; }
    [JsonPropertyName("currentSha256")] public string CurrentSha256 { get; set; } = string.Empty;
    [JsonPropertyName("encoding")] public string? Encoding { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("warnings")] public List<string> Warnings { get; set; } = [];

    [JsonIgnore] internal byte[]? NewBytes { get; set; }
}

public sealed class ChatFileApplyResult
{
    [JsonPropertyName("ok")] public bool Ok { get; set; }
    [JsonPropertyName("conflict")] public bool Conflict { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("path")] public string? Path { get; set; }
    [JsonPropertyName("displayPath")] public string? DisplayPath { get; set; }
    [JsonPropertyName("created")] public bool Created { get; set; }
    [JsonPropertyName("bytes")] public long Bytes { get; set; }
}

/// <summary>Reads files for the chat and turns proposals into reviewed writes. Shared by the MCP server and the web app.</summary>
public sealed class ChatFileService
{
    public const long MaxReadBytes = 20L * 1024 * 1024;
    public const long MaxCopyBytes = 50L * 1024 * 1024;
    public const int MaxContentChars = 2_000_000;
    private const int DiffTextLimit = 400_000;

    public ChatFileScope Scope { get; }

    public ChatFileService(ChatFileScope scope) => Scope = scope;

    public static string Sha256Hex(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    /// <summary>Reads a text / CSV / JSON file (decoded), an xlsx workbook (cell text per sheet), the text of a PDF or Word file (or, asDocument, of a workbook), or a folder listing.</summary>
    public object Read(string path, int maxChars = 60_000, int offsetLine = 1, int maxRowsPerSheet = 200, bool asDocument = false)
    {
        var full = Scope.Resolve(path);
        if (Scope.IsBaseDirectory(full) && !Scope.IsInWorkspace(full))
        {
            var folders = Scope.WorkspaceRoots.Select(Scope.Display).ToList();
            var entries = Scope.WorkspaceRoots
                .Where(r => Directory.Exists(r) && !ChatFileScope.IsSymlinkOrJunction(r))
                .Select(r => new { name = Scope.Display(r), kind = "folder", size = (long?)null, modified = new DirectoryInfo(r).LastWriteTime })
                .ToList();
            return new { path = full, displayPath = "", kind = "folder", folders, entries, truncated = false };
        }
        if (Scope.CheckRead(full, path) is { } denied) return new { error = denied, path = full };
        if (Directory.Exists(full))
        {
            var entries = new DirectoryInfo(full).EnumerateFileSystemInfos()
                .OrderBy(e => e is FileInfo).ThenBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                .Take(300)
                .Select(e => new { name = e.Name, kind = e is DirectoryInfo ? "folder" : "file", size = (e as FileInfo)?.Length, modified = e.LastWriteTime })
                .ToList();
            return new { path = full, displayPath = Scope.Display(full), kind = "folder", entries, truncated = entries.Count >= 300 };
        }
        if (!File.Exists(full)) return new { error = "File not found.", path = full, displayPath = Scope.Display(full), exists = false, writable = Scope.CheckWrite(full).Error is null };

        var info = new FileInfo(full);
        if (info.Length > MaxReadBytes) return new { error = $"The file is larger than {MaxReadBytes / 1024 / 1024} MB.", path = full, size = info.Length };
        var bytes = File.ReadAllBytes(full);
        var sha = Sha256Hex(bytes);
        var ext = Path.GetExtension(full).ToLowerInvariant();
        var (writeError, outside) = Scope.CheckWrite(full);
        if (DocumentText.IsWorkbook(ext) && !asDocument)
        {
            try
            {
                using var ms = new MemoryStream(bytes);
                var sheets = XlsxReader.Read(ms, Math.Clamp(maxRowsPerSheet, 1, 2000));
                return new
                {
                    path = full, displayPath = Scope.Display(full), kind = "xlsx", size = info.Length, sha256 = sha,
                    note = "Cell text only (formulas, formatting and dates as stored). For a workbook written as a document (a specification on merged cells, text boxes), read it again with asDocument: true. xlsx files cannot be edited from the chat; propose a CSV or copy the file instead.",
                    sheets = sheets.Select(s => new { name = s.Name, totalRows = s.TotalRows, totalColumns = s.TotalColumns, truncated = s.Truncated, rows = s.Rows })
                };
            }
            catch (Exception ex) when (ex is InvalidDataException or System.Xml.XmlException or IOException)
            {
                return new { error = "Could not read the workbook: " + ex.Message, path = full };
            }
        }
        if (DocumentText.CanRead(ext) || DocumentText.IsWorkbook(ext))
        {
            var document = DocumentText.Read(full);
            if (document.Problem is not null)
            {
                var why = document.Problem switch { "scanned" => "It has no text inside (a scanned image?).", "locked" => "It is password-protected.", _ => "It may be damaged." };
                return new { error = "Could not read the document. " + why, path = full, problem = document.Problem };
            }
            var part = Window(document.Text, offsetLine, maxChars);
            return new
            {
                path = full, displayPath = Scope.Display(full), kind = ext == ".pdf" ? "pdf" : DocumentText.IsWorkbook(ext) ? "xlsx" : "word", size = info.Length, sha256 = sha,
                note = "Text only, without layout. PDF, Word and Excel files cannot be edited from the chat.",
                pages = document.Pages, totalLines = part.TotalLines, fromLine = part.From, toLine = part.To, truncated = part.To < part.TotalLines || document.Truncated,
                nextOffsetLine = part.To < part.TotalLines ? part.To + 1 : (int?)null,
                text = part.Text
            };
        }
        if (TextFileCodec.LooksBinary(bytes))
        {
            return new { path = full, displayPath = Scope.Display(full), kind = "binary", size = info.Length, sha256 = sha, note = "Binary file: its content cannot be shown. It can still be placed elsewhere with propose_file_edit copyFrom." };
        }

        var decoded = TextFileCodec.Decode(bytes);
        var window = Window(decoded.Text, offsetLine, maxChars);
        return new
        {
            path = full, displayPath = Scope.Display(full), kind = "text", size = info.Length, sha256 = sha,
            encoding = decoded.Encoding, newLine = decoded.NewLine == "\r\n" ? "CRLF" : "LF",
            totalLines = window.TotalLines, endsWithNewLine = decoded.Text.EndsWith('\n'), fromLine = window.From, toLine = window.To, truncated = window.To < window.TotalLines,
            nextOffsetLine = window.To < window.TotalLines ? window.To + 1 : (int?)null,
            writable = writeError is null, outsideWorkspace = outside,
            text = window.Text
        };
    }

    /// <summary>The lines from offsetLine that fit into maxChars (at least one). From and To are 1-based.</summary>
    private static (string Text, int From, int To, int TotalLines) Window(string text, int offsetLine, int maxChars)
    {
        var lines = text.Split('\n');
        // A final line break ends the last line; it is not an extra empty line.
        if (lines.Length > 1 && lines[^1].Length == 0) lines = lines[..^1];
        var start = Math.Clamp(offsetLine, 1, Math.Max(1, lines.Length)) - 1;
        var sb = new System.Text.StringBuilder();
        var end = start;
        for (; end < lines.Length; end++)
        {
            var line = lines[end].TrimEnd('\r');
            if (sb.Length + line.Length + 1 > maxChars && end > start) break;
            sb.Append(line).Append('\n');
        }
        return (sb.ToString(), start + 1, end, lines.Length);
    }

    /// <summary>Works out what a proposal would write, without writing. Error is set when it cannot be applied.</summary>
    public ChatFilePlan Plan(ChatFileEditRequest request)
    {
        var plan = new ChatFilePlan();
        if (string.IsNullOrWhiteSpace(request.Path)) { plan.Error = "path is required."; return plan; }
        string full;
        try { full = Scope.Resolve(request.Path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { plan.Error = "Invalid path: " + ex.Message; return plan; }
        plan.Path = full;
        plan.DisplayPath = Scope.Display(full);

        var modes = (request.Content is not null ? 1 : 0) + (request.Edits is { Count: > 0 } ? 1 : 0) + (!string.IsNullOrWhiteSpace(request.CopyFrom) ? 1 : 0);
        if (modes != 1) { plan.Error = "Give exactly one of content, edits or copyFrom."; return plan; }

        var (writeError, outside) = Scope.CheckWrite(full, request.Path);
        plan.Outside = outside;
        if (writeError is not null) { plan.Error = writeError; return plan; }

        byte[]? current = null;
        if (File.Exists(full))
        {
            var len = new FileInfo(full).Length;
            if (len > MaxCopyBytes) { plan.Error = "The existing file is too large to replace from the chat."; return plan; }
            current = File.ReadAllBytes(full);
            plan.Exists = true;
            plan.BeforeSize = current.Length;
            plan.CurrentSha256 = Sha256Hex(current);
        }
        var currentBinary = current is not null && (TextFileCodec.LooksBinary(current) || IsZipLike(full));
        TextFileCodec.Decoded? currentText = current is not null && !currentBinary ? TextFileCodec.Decode(current) : null;
        if (currentText is not null)
        {
            plan.Before = currentText.Text;
            plan.Encoding = currentText.Encoding;
        }

        if (!string.IsNullOrWhiteSpace(request.CopyFrom))
        {
            plan.Mode = "copy";
            plan.Encoding = null;   // bytes are copied as they are
            var src = Scope.Resolve(request.CopyFrom);
            plan.CopyFrom = src;
            if (Scope.CheckRead(src, request.CopyFrom) is { } readError) { plan.Error = "copyFrom: " + readError; return plan; }
            if (!File.Exists(src)) { plan.Error = "copyFrom: file not found."; return plan; }
            if (new FileInfo(src).Length > MaxCopyBytes) { plan.Error = $"copyFrom: larger than {MaxCopyBytes / 1024 / 1024} MB."; return plan; }
            if (src.Equals(full, StringComparison.OrdinalIgnoreCase)) { plan.Error = "copyFrom and path are the same file."; return plan; }
            var bytes = File.ReadAllBytes(src);
            plan.NewBytes = bytes;
            plan.AfterSize = bytes.Length;
            plan.Binary = TextFileCodec.LooksBinary(bytes) || IsZipLike(src) || currentBinary;
            if (!plan.Binary) plan.After = TextFileCodec.Decode(bytes).Text;
            else plan.Before = null;
            if (!Path.GetExtension(src).Equals(Path.GetExtension(full), StringComparison.OrdinalIgnoreCase))
                plan.Warnings.Add($"The file type changes ({Path.GetExtension(src)} -> {Path.GetExtension(full)}).");
        }
        else
        {
            if (currentBinary) { plan.Error = "The existing file is binary (e.g. xlsx) and cannot be edited as text. Propose a new CSV/text file or use copyFrom."; return plan; }
            string next;
            if (request.Edits is { Count: > 0 })
            {
                plan.Mode = "edits";
                if (currentText is null) { plan.Error = "edits need an existing file; use content to create a new file."; return plan; }
                next = currentText.Text;
                for (var i = 0; i < request.Edits.Count; i++)
                {
                    var e = request.Edits[i];
                    if (string.IsNullOrEmpty(e.OldText)) { plan.Error = $"edits[{i}].oldText is empty."; return plan; }
                    var oldText = MatchNewLines(e.OldText, next);
                    var first = next.IndexOf(oldText, StringComparison.Ordinal);
                    if (first < 0) { plan.Error = $"edits[{i}].oldText was not found in the file (read it again with read_local_file)."; return plan; }
                    if (next.IndexOf(oldText, first + 1, StringComparison.Ordinal) >= 0) { plan.Error = $"edits[{i}].oldText occurs more than once; include more surrounding text."; return plan; }
                    next = string.Concat(next.AsSpan(0, first), MatchNewLines(e.NewText ?? string.Empty, next), next.AsSpan(first + oldText.Length));
                }
            }
            else
            {
                plan.Mode = "content";
                next = request.Content!;
            }
            if (next.Length > MaxContentChars) { plan.Error = "The new content is too large (2M characters max)."; return plan; }
            if (IsZipLike(full)) { plan.Error = $"{Path.GetExtension(full)} files cannot be written as text. Use .csv, or copyFrom to place an existing file."; return plan; }

            var encoding = currentText?.Encoding ?? DefaultEncodingFor(full);
            var newLine = currentText?.NewLine;
            plan.Encoding = encoding;
            plan.NewBytes = TextFileCodec.Encode(next, encoding, newLine);
            plan.After = TextFileCodec.Decode(plan.NewBytes).Text;
            plan.AfterSize = plan.NewBytes.Length;
            if (encoding == "shift_jis" && !RoundTrips(next, plan.After))
                plan.Warnings.Add("Some characters cannot be stored in Shift_JIS and will be replaced.");
            if (Path.GetExtension(full).Equals(".json", StringComparison.OrdinalIgnoreCase))
            {
                try { System.Text.Json.JsonDocument.Parse(next).Dispose(); }
                catch (System.Text.Json.JsonException ex) { plan.Warnings.Add("Not valid JSON: " + ex.Message); }
            }
        }

        if (plan.Exists && plan.NewBytes is not null && Sha256Hex(plan.NewBytes) == plan.CurrentSha256)
            plan.Warnings.Add("No change: the file already has this content.");
        if (outside) plan.Warnings.Add("Outside the workspace: the user must confirm writing here.");
        if (plan.Before is { Length: > DiffTextLimit }) plan.Before = plan.Before[..DiffTextLimit] + "\n…";
        if (plan.After is { Length: > DiffTextLimit }) plan.After = plan.After[..DiffTextLimit] + "\n…";
        return plan;
    }

    /// <summary>Writes an approved proposal. Overwrites only the exact file the user reviewed (expectedSha256).</summary>
    public ChatFileApplyResult Apply(ChatFileEditRequest request)
    {
        var plan = Plan(request);
        var result = new ChatFileApplyResult { Path = plan.Path, DisplayPath = plan.DisplayPath };
        if (plan.Error is not null || plan.NewBytes is null) { result.Error = plan.Error ?? "Nothing to write."; return result; }
        if (plan.Outside && !request.ConfirmOutside) { result.Error = "Writing outside the workspace needs the user's confirmation."; return result; }
        if (request.ExpectedSha256 is null)
        {
            result.Error = "expectedSha256 is required (the hash of the file the user reviewed, or \"\" for a new file).";
            return result;
        }
        // CurrentSha256 is "" when the file does not exist, so "" means "the user reviewed a new file".
        if (!string.Equals(request.ExpectedSha256, plan.CurrentSha256, StringComparison.OrdinalIgnoreCase))
        {
            result.Conflict = true;
            result.Error = !plan.Exists ? "The file was removed after it was reviewed. Review the proposal again."
                : request.ExpectedSha256 == string.Empty ? "A file with this name was created after the proposal was reviewed. Review it again."
                : "The file changed on disk after it was reviewed. Review the proposal again.";
            return result;
        }

        var (recheckError, _) = Scope.CheckWrite(plan.Path, request.Path);
        if (recheckError is not null) { result.Error = recheckError; return result; }

        Directory.CreateDirectory(Path.GetDirectoryName(plan.Path)!);
        var temp = plan.Path + ".chat-" + Guid.NewGuid().ToString("N")[..8] + ".tmp";
        try
        {
            File.WriteAllBytes(temp, plan.NewBytes);
            File.Move(temp, plan.Path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp)) File.Delete(temp);
        }
        result.Ok = true;
        result.Created = !plan.Exists;
        result.Bytes = plan.NewBytes.Length;
        return result;
    }

    private static bool IsZipLike(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".xlsx" or ".xlsm" or ".docx" or ".docm" or ".pptx" or ".zip" or ".pdf" or ".png" or ".jpg" or ".jpeg" or ".gif";

    private static string DefaultEncodingFor(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".ps1" or ".psm1" or ".csv" or ".tsv" ? "utf-8-bom" : "utf-8";

    private static bool RoundTrips(string intended, string stored) =>
        intended.Replace("\r\n", "\n").Replace('\r', '\n') == stored.Replace("\r\n", "\n").Replace('\r', '\n');

    // The model usually writes \n; match the file's line breaks so replacements still find their text.
    private static string MatchNewLines(string s, string file)
    {
        if (!file.Contains("\r\n") || s.Contains("\r\n")) return s;
        return s.Replace("\n", "\r\n");
    }
}
