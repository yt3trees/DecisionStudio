using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Core.Work;

namespace Decision.Core.Ask;

/// <summary>"Ask in bulk": every question becomes a column answered for every row by the decision model.</summary>
public sealed partial class AskService(
    WorkFolder folder,
    DecisionExecutionService decisions,
    IPipelineAiRunner ai,
    PipelineStore pipelines,
    DecisionProfileStore profiles)
{
    public const int MaxRows = 5000;
    public const int MaxQuestions = 20;
    public const double SureBoolean = 0.8;
    public const double SureChoice = 0.7;
    private const int Parallel = 6;
    /// <summary>
    /// Measured with GitHub Copilot: 80,000 characters of dense Japanese are taken and 90,000 are not, and up to here a longer
    /// text was answered as well as a short one.
    /// </summary>
    public const int MaxTextPerValue = 64000;
    private const int OldTextPerValue = 32000;
    internal const int MinTextPerValue = 16000;
    private const string RowsFile = "rows.json";
    private const string AnswersFile = "answers.json";

    // Guards read-change-write of work.json and answers.json: a run saves while the screen edits.
    private readonly object _gate = new();
    // Prevents overlapping RunAsync calls on the same job id from racing on answers.json.
    private readonly ConcurrentDictionary<string, byte> _activeRuns = new(StringComparer.Ordinal);

    public async Task<AskView> CreateAsync(AskCreateRequest request, CancellationToken cancellationToken = default)
    {
        var ja = IsJapanese(request.Lang);
        var id = WorkFolder.NewId();
        var files = request.Files is { Count: > 0 } given ? given : null;
        var text = request.Text?.Trim();
        var readOptions = BuildReadOptions(request.ImageReadMode, request.ImageAiEngine, request.ImageAiModel);
        try
        {
            TableData table;
            List<string> paths = [];
            if (files is not null)
            {
                paths = await folder.StageAsync(id, files, cancellationToken);
                table = await ReadAsync(paths, request.Sheet, request.HeaderRow, readOptions, cancellationToken);
            }
            else if (!string.IsNullOrWhiteSpace(request.Sample))
            {
                paths = await folder.StageAsync(id, SampleFiles(request.Sample), cancellationToken);
                table = await ReadAsync(paths, request.Sheet, request.HeaderRow, readOptions, cancellationToken);
            }
            else if (!string.IsNullOrEmpty(text))
            {
                table = ParseText(text, ja);
            }
            else
            {
                throw new AskException("empty", "Nothing was handed over.");
            }

            // A cover page alone has no rows below its headings: such a workbook is a document, not an empty list.
            if (table is { Rows.Count: 0, Kind: "table" } && IsOneWorkbook(paths))
            {
                table = await ReadAsync(paths, null, null, readOptions, cancellationToken, asDocuments: true);
            }

            if (table.Rows.Count == 0)
            {
                var problem = table.Problems.Count > 0 ? table.Problems[0].Code : "empty";
                throw new AskException(problem, "Nothing to read: " + string.Join(", ", table.Problems.Select(p => $"{p.File} ({p.Code})")));
            }

            var now = DateTimeOffset.Now;
            var work = new AskWork
            {
                Id = id,
                Name = table.Name,
                CreatedAt = now,
                UpdatedAt = now,
                Files = paths.Select(p => Path.GetFileName(p)).ToList(),
                TextLimit = MaxTextPerDocument,
                ImageReadMode = CanonicalImageReadMode(request.ImageReadMode),
                OcrWarning = table.WarningCode
            };
            Apply(work, table, request.HeaderRow);
            folder.Save(id, table.Rows, RowsFile);
            folder.Save(id, work);
            return new AskView(work, table.Rows, []);
        }
        catch
        {
            folder.Delete(id); // Nothing to come back to.
            throw;
        }
    }

    private static bool IsOneWorkbook(IReadOnlyList<string> files) => files.Count == 1 && DocumentText.IsWorkbook(Path.GetExtension(files[0]));

    /// <summary>Images are cached beside the ask work (history/ocr-cache), the same place the pipeline uses.</summary>
    private string OcrCacheDirectory
    {
        get
        {
            var askDir = Path.GetFullPath(folder.Directory).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var parent = Path.GetDirectoryName(askDir) ?? askDir;
            return Path.Combine(parent, "ocr-cache");
        }
    }

    private DocumentReadOptions BuildReadOptions(string? imageReadMode, string? aiEngine = null, string? aiModel = null) => new()
    {
        ImageMode = ImageReadModes.Parse(imageReadMode),
        AiEngine = aiEngine,
        AiModel = aiModel,
        CacheDirectory = OcrCacheDirectory,
        AiRunner = ai
    };

    private static string CanonicalImageReadMode(string? value) => ImageReadModes.Parse(value) switch
    {
        ImageReadMode.Ai => "ai",
        ImageReadMode.Off => "off",
        _ => "local"
    };

    private static TableData Read(IReadOnlyList<string> paths, string? sheet, int? headerRow, CancellationToken cancellationToken, bool asDocuments = false)
    {
        try
        {
            return TableReader.Read(paths, string.IsNullOrWhiteSpace(sheet) ? null : sheet, headerRow, MaxRows, cancellationToken, asDocuments);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or AskException))
        {
            // Workbook and text readers each have their own exception types; all of them mean the same to the user.
            throw new AskException("unreadable", ex.Message);
        }
    }

    private static async Task<TableData> ReadAsync(IReadOnlyList<string> paths, string? sheet, int? headerRow,
        DocumentReadOptions readOptions, CancellationToken cancellationToken, bool asDocuments = false)
    {
        try
        {
            return await TableReader.ReadAsync(paths, string.IsNullOrWhiteSpace(sheet) ? null : sheet, headerRow, MaxRows, readOptions, cancellationToken, asDocuments);
        }
        catch (Exception ex) when (ex is not (OperationCanceledException or AskException))
        {
            throw new AskException("unreadable", ex.Message);
        }
    }

    /// <summary>
    /// Resolves a file staged in ask/&lt;id&gt;/files/. Throws for a missing file or any name that would leave that folder.
    /// </summary>
    public string GetStagedFilePath(string id, string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName)) throw new AskException("badPath", "A file name is required.");
        var name = fileName.Trim();
        if (Path.IsPathRooted(name) || name.Replace('\\', '/').Contains('/') || name is "." or "..")
        {
            throw new AskException("badPath", $"Not a staged file name: {fileName}");
        }

        var filesDir = Path.GetFullPath(Path.Combine(folder.PathOf(id), "files"))
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var full = Path.GetFullPath(Path.Combine(filesDir, name));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (!full.StartsWith(filesDir + Path.DirectorySeparatorChar, comparison))
        {
            throw new AskException("badPath", $"Not a staged file: {fileName}");
        }

        if (!File.Exists(full)) throw new FileNotFoundException($"Staged file not found: {fileName}");
        return full;
    }

    /// <summary>Only files under the samples/ folder beside pipelines/ may be named.</summary>
    private List<QuickInputFile> SampleFiles(string sample)
    {
        var relative = sample.Trim().Replace('\\', '/');
        var root = Path.GetFullPath(Path.Combine(DataDirectory, "samples")) + Path.DirectorySeparatorChar;
        var full = Path.IsPathRooted(relative) || relative.Split('/').Contains("..") ? string.Empty : pipelines.ResolveInputPath(relative);
        if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase)) throw new AskException("badSample", $"Not a sample: {sample}");
        var paths = File.Exists(full) ? [full]
            : Directory.Exists(full) ? Directory.EnumerateFiles(full)
                .Where(f => !MacMetadataFiles.IsMacMetadataFile(Path.GetFileName(f)) && TableReader.CanRead(f))
                .Order(StringComparer.OrdinalIgnoreCase).Take(MaxRows).ToList()
            : [];
        if (paths.Count == 0) throw new AskException("badSample", $"Sample not found: {sample}");
        return paths.Select(p => new QuickInputFile { Name = Path.GetFileName(p), Data = File.ReadAllBytes(p) }).ToList();
    }

    private string DataDirectory =>
        Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(pipelines.RootDirectory)))!;

    /// <summary>Tabs or comma-separated lines with the same number of fields are a list; anything else is one item per paragraph or line.</summary>
    public static TableData ParseText(string text, bool ja)
    {
        var lines = text.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var filled = lines.Where(l => l.Trim().Length > 0).ToList();
        var name = ja ? "貼り付けた内容" : "Pasted text";
        List<Dictionary<string, object?>>? rows = null;
        if (filled.Count > 1 && filled[0].Contains('\t'))
        {
            rows = SimpleCsvParser.ParseToRecords(text, delimiter: '\t');
        }
        else if (filled.Count > 1 && filled[0].Contains(','))
        {
            // Prose has commas too: a list has short headings and every line has as many fields as they are.
            var parsed = SimpleCsvParser.ParseRows(text).Where(r => r.Any(v => v.Trim().Length > 0)).ToList();
            if (parsed.Count > 1 && parsed[0].Count > 1 && parsed[0].All(h => h.Trim().Length is > 0 and <= 30)
                && parsed.All(r => r.Count == parsed[0].Count))
            {
                rows = SimpleCsvParser.ParseToRecords(text);
            }
        }

        if (rows is null)
        {
            var column = ja ? "内容" : "text";
            var blocks = lines.Any(l => l.Trim().Length == 0)
                ? Regex.Split(string.Join('\n', lines), @"\n\s*\n").Select(b => b.Trim()).Where(b => b.Length > 0)
                : filled.Select(l => l.Trim());
            rows = blocks.Select(b => new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase) { [column] = b }).ToList();
        }

        var columns = rows.SelectMany(r => r.Keys).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return new TableData { Name = name, Columns = columns, Rows = rows.Take(MaxRows).ToList(), Truncated = rows.Count > MaxRows };
    }

    private static void Apply(AskWork work, TableData table, int? headerRow)
    {
        work.Kind = table.Kind;
        work.Columns = table.Columns.Select(c => Describe(c, table.Rows)).ToList();
        // Documents send their text only: file names often carry people's names.
        work.SendColumns = table.Kind == "documents"
            ? [TableReader.ContentColumn]
            : work.Columns.Where(c => !c.Personal).Select(c => c.Name).ToList();
        work.Count = table.Rows.Count;
        work.Truncated = table.Truncated;
        work.Problems = table.Problems.Select(p => new AskProblem { File = p.File, Code = p.Code }).ToList();
        work.Sheets = table.Sheets;
        work.Sheet = table.Sheet;
        work.HeaderRow = headerRow;
        work.LooksLikeDocument = table.LooksLikeDocument;
    }

    private static AskColumn Describe(string column, List<Dictionary<string, object?>> rows)
    {
        var values = rows.Select(r => RecordTemplateRenderer.FormatValue(r.GetValueOrDefault(column))).Where(v => v.Trim().Length > 0).Take(50).ToList();
        var sample = values.Count > 0 ? values[0].ReplaceLineEndings(" ") : string.Empty;
        return new AskColumn { Name = column, Sample = sample.Length > 40 ? sample[..40] + "…" : sample, Personal = PersonalData.Looks(column, values) };
    }

    public List<AskListItem> List() => folder.Ids()
        .Select(TryLoad).OfType<AskWork>()
        .OrderByDescending(w => w.UpdatedAt)
        .Take(20)
        .Select(w => new AskListItem(w.Id, w.Name, w.Kind, w.Count, w.Questions.Count, w.UpdatedAt))
        .ToList();

    private AskWork? TryLoad(string id)
    {
        try { return folder.Load<AskWork>(id); }
        catch (Exception ex) when (ex is JsonException or IOException) { return null; } // One broken folder must not hide the rest.
    }

    private AskWork Work(string id)
    {
        lock (_gate)
        {
            var work = folder.Load<AskWork>(id) ?? throw new FileNotFoundException($"Not found: {id}");
            if (work.TextLimit != MaxTextPerDocument) ForgetCutRows(work);
            return work;
        }
    }

    /// <summary>Answers given when less (or more) of a long text was read are asked again: the screen would show them as read up to today's limit.</summary>
    private void ForgetCutRows(AskWork work)
    {
        var read = Math.Min(work.TextLimit > 0 ? work.TextLimit : OldTextPerValue, MaxTextPerDocument);
        var cut = Rows(work.Id)
            .Select((row, i) => (i, Long: row.Values.Any(v => v is not null && RecordTemplateRenderer.FormatValue(v).Length > read)))
            .Where(x => x.Long).Select(x => x.i).ToHashSet();
        if (cut.Count > 0)
        {
            var answers = AllAnswers(work.Id);
            foreach (var i in cut) answers.Remove(i);
            folder.Save(work.Id, answers, AnswersFile);
            folder.Save(work.Id, Finds(work.Id).Where(f => !cut.Contains(f.Row)).ToList(), FindsFile);
            work.Marks.RemoveAll(m => cut.Contains(m.Row));
        }

        work.TextLimit = MaxTextPerDocument;
        folder.Save(work.Id, work);
    }

    private List<Dictionary<string, object?>> Rows(string id)
    {
        var loaded = folder.Load<List<Dictionary<string, object?>>>(id, RowsFile);
        if (loaded is null) return [];
        return loaded.Select(row =>
        {
            var dict = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (k, v) in row) dict.TryAdd(k, v);
            return dict;
        }).ToList();
    }

    private Dictionary<int, Dictionary<string, AskAnswer>> AllAnswers(string id) =>
        folder.Load<Dictionary<int, Dictionary<string, AskAnswer>>>(id, AnswersFile) ?? [];

    public AskView Get(string id, bool withRows = true)
    {
        lock (_gate)
        {
            var work = Work(id);
            return View(work, withRows ? Rows(id) : null, Current(work, AllAnswers(id)));
        }
    }

    /// <summary>Marks made on an earlier wording of a question or different sent columns are kept on disk but not shown.</summary>
    private AskView View(AskWork work, List<Dictionary<string, object?>>? rows, Dictionary<int, Dictionary<string, AskAnswer>> answers)
    {
        var questions = work.Questions.ToDictionary(q => q.Name, Fingerprint, StringComparer.OrdinalIgnoreCase);
        var sent = SentFingerprint(work);
        work.Marks = work.Marks.Where(m => m.Sent == sent && questions.TryGetValue(m.Question, out var f) && f == m.Fingerprint).ToList();
        return new AskView(work, rows, answers, CurrentFinds(work));
    }

    /// <summary>Answers to the questions as they are now, about the columns sent now.</summary>
    private static Dictionary<int, Dictionary<string, AskAnswer>> Current(AskWork work, Dictionary<int, Dictionary<string, AskAnswer>> all)
    {
        var questions = work.Questions.ToDictionary(q => q.Name, q => (q.Name, Fingerprint: Fingerprint(q)), StringComparer.OrdinalIgnoreCase);
        var sent = SentFingerprint(work);
        var result = new Dictionary<int, Dictionary<string, AskAnswer>>();
        foreach (var (row, answers) in all)
        {
            var kept = new Dictionary<string, AskAnswer>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in answers)
            {
                if (!questions.TryGetValue(key, out var q) || value.Question != q.Fingerprint || value.Sent != sent) continue;
                // Prefer the exact-case match if a legacy answers.json contains case-colliding keys (e.g. "q1" and "Q1").
                if (!kept.ContainsKey(q.Name) || key.Equals(q.Name, StringComparison.Ordinal))
                {
                    kept[q.Name] = value;
                }
            }

            if (kept.Count > 0) result[row] = kept;
        }

        return result;
    }

    private static string QuestionSignature(IReadOnlyList<DecisionQuestionDef> questions) =>
        string.Join('\0', questions.Select(q => $"{q.Name}:{Fingerprint(q)}"));

    private static string Hash(object value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value))), 0, 8).ToLowerInvariant();

    public static string Fingerprint(DecisionQuestionDef q) => Hash(new object?[]
    {
        q.Kind.ToLowerInvariant(), q.Instructions, q.WhenTrue ?? "", q.WhenFalse ?? "",
        q.Options?.Select(o => new[] { o.Value, o.Description ?? "" }), q.Levels?.Select(l => new[] { l.Label, l.Description ?? "" })
    });

    private static string SentFingerprint(AskWork work) => Hash(work.SendColumns.Order(StringComparer.Ordinal).ToArray());

    public bool Delete(string id)
    {
        lock (_gate) return folder.Delete(id);
    }

    public AskView Update(string id, AskUpdateRequest request)
    {
        lock (_gate)
        {
            var work = Work(id);
            var prevSent = SentFingerprint(work);
            var prevQuestions = QuestionSignature(work.Questions);
            if (!string.IsNullOrWhiteSpace(request.Name)) work.Name = request.Name.Trim();
            if (request.SendColumns is { } send)
            {
                work.SendColumns = work.Columns.Select(c => c.Name).Where(c => send.Contains(c, StringComparer.OrdinalIgnoreCase)).ToList();
            }

            if (request.Questions is { } questions)
            {
                if (questions.Count > MaxQuestions) throw new AskException("tooManyQuestions", $"At most {MaxQuestions} questions.");
                if (QuestionCheck.FirstProblem(questions) is { } problem) throw new AskException("badQuestion", problem);
                foreach (var q in questions) q.Kind = q.Kind.ToLowerInvariant();
                work.Questions = questions;
            }

            if (SentFingerprint(work) != prevSent || QuestionSignature(work.Questions) != prevQuestions)
            {
                work.Revision++;
            }

            work.Labels = LabelsFor(work.Questions, request.Labels ?? work.Labels);
            work.AsIs = work.Questions
                .Where(q => request.AsIs?.Contains(q.Name, StringComparer.OrdinalIgnoreCase) == true || work.AsIs.Contains(Fingerprint(q)))
                .Select(Fingerprint)
                .Distinct()
                .ToList();

            work.UpdatedAt = DateTimeOffset.Now;
            folder.Save(id, work);
            return View(work, null, Current(work, AllAnswers(id)));
        }
    }

    /// <summary>
    /// Reads the workbook again: another sheet or heading row of the list, or the whole workbook as one document.
    /// Questions stay; answers were about other rows.
    /// </summary>
    public AskView Reread(string id, string? sheet, int? headerRow, CancellationToken cancellationToken = default, bool asDocument = false)
    {
        lock (_gate)
        {
            var work = Work(id);
            if (!IsOneWorkbook(work.Files)) throw new AskException("noSheets", "This has no sheets to choose from.");
            var table = Read([Path.Combine(folder.PathOf(id), "files", work.Files[0])], sheet, headerRow, cancellationToken, asDocument);
            if (table.Rows.Count == 0) throw new AskException(table.Problems.Count > 0 ? table.Problems[0].Code : "empty", "Nothing to read there.");
            Apply(work, table, asDocument ? null : headerRow);
            work.Marks.Clear();
            work.Revision++;
            folder.Save(id, new List<AskFind>(), FindsFile);
            work.UpdatedAt = DateTimeOffset.Now;
            folder.Save(id, new Dictionary<int, Dictionary<string, AskAnswer>>(), AnswersFile);
            folder.Save(id, table.Rows, RowsFile);
            folder.Save(id, work);
            return new AskView(work, table.Rows, []);
        }
    }

    public void Mark(string id, int row, string question, bool right)
    {
        lock (_gate)
        {
            var work = Work(id);
            var q = work.Questions.FirstOrDefault(x => x.Name.Equals(question, StringComparison.OrdinalIgnoreCase))
                ?? throw new AskException("badQuestion", $"Unknown question: {question}");
            if (row < 0 || row >= work.Count) throw new AskException("badRow", $"Unknown row: {row}");
            work.Marks.RemoveAll(m => m.Row == row && m.Question.Equals(q.Name, StringComparison.OrdinalIgnoreCase));
            work.Marks.Add(new AskMark { Row = row, Question = q.Name, Right = right, Fingerprint = Fingerprint(q), Sent = SentFingerprint(work) });
            folder.Save(id, work);
        }
    }

    /// <summary>
    /// Answers the cells that have no answer yet, one call per row. Stopped early (the client went away, or the same
    /// failure keeps coming back) the finished rows stay saved.
    /// </summary>
    public async Task RunAsync(string id, AskRunRequest request, Func<string, object, Task> onEvent, CancellationToken cancellationToken = default)
    {
        if (!_activeRuns.TryAdd(id, 0)) throw new AskException("alreadyRunning", "This job is already running.");
        try
        {
            await RunCoreAsync(id, request, onEvent, cancellationToken);
        }
        finally
        {
            _activeRuns.TryRemove(id, out _);
        }
    }

    private async Task RunCoreAsync(string id, AskRunRequest request, Func<string, object, Task> onEvent, CancellationToken cancellationToken)
    {
        AskWork work;
        List<Dictionary<string, object?>> rows;
        Dictionary<int, Dictionary<string, AskAnswer>> have;
        lock (_gate)
        {
            work = Work(id);
            rows = Rows(id);
            have = Current(work, AllAnswers(id));
        }

        if (work.SendColumns.Count == 0) throw new AskException("noColumns", "No column is chosen to send.");
        var questions = work.Questions
            .Where(q => request.Questions is not { Count: > 0 } only || only.Contains(q.Name, StringComparer.OrdinalIgnoreCase))
            .ToList();
        var wanted = request.Rows?.ToHashSet();
        var targets = Enumerable.Range(0, rows.Count)
            .Where(i => wanted?.Contains(i) != false)
            .Select(i => (Row: i, Missing: questions.Where(q => have.GetValueOrDefault(i)?.ContainsKey(q.Name) != true).ToList()))
            .Where(t => t.Missing.Count > 0)
            .Take(request.Limit is > 0 ? request.Limit.Value : int.MaxValue)
            .ToList();

        var watch = Stopwatch.StartNew();
        await onEvent("start", new { total = targets.Count, cells = targets.Sum(t => t.Missing.Count) });

        var sent = SentFingerprint(work);
        var pending = new Dictionary<int, Dictionary<string, AskAnswer>>();
        var state = new object();
        var writing = new SemaphoreSlim(1, 1);
        var answered = 0;
        var failed = 0;
        var streak = 0;
        string? streakKind = null;
        (string Kind, string Message)? stopped = null;
        var lastSave = TimeSpan.Zero;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        void Flush()
        {
            Dictionary<int, Dictionary<string, AskAnswer>> batch;
            lock (state)
            {
                batch = new(pending);
                pending.Clear();
                lastSave = watch.Elapsed;
            }

            if (batch.Count > 0) Keep(id, work.Revision, batch);
        }

        try
        {
            await System.Threading.Tasks.Parallel.ForEachAsync(targets, new ParallelOptions { MaxDegreeOfParallelism = Parallel, CancellationToken = stop.Token }, async (target, token) =>
            {
                object message;
                try
                {
                    var answers = await AskRowAsync(work, rows[target.Row], target.Missing, sent, request.Mode, token);
                    lock (state)
                    {
                        pending[target.Row] = answers;
                        answered++;
                        streak = 0;
                    }

                    message = new { row = target.Row, answers };
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !token.IsCancellationRequested)
                {
                    var kind = ex is DecisionBackendException backend ? backend.ErrorKind : ex is OperationCanceledException ? "timeout" : "unavailable";
                    lock (state)
                    {
                        failed++;
                        // One text that is too long says nothing about the next one.
                        streak = kind == "tooLarge" ? 0 : kind == streakKind ? streak + 1 : 1;
                        streakKind = kind;
                        // Not signed in, no model and the like fail every row the same way: do not go through them all.
                        if (streak >= (kind == "unauthorized" ? 3 : 5))
                        {
                            stopped ??= (kind, ex.Message);
                            stop.Cancel();
                        }
                    }

                    message = new { row = target.Row, error = ex.Message, errorKind = kind };
                }

                if (watch.Elapsed - lastSave >= TimeSpan.FromSeconds(1)) Flush();
                await writing.WaitAsync(token);
                try { await onEvent("row", message); }
                finally { writing.Release(); }
            });
        }
        catch (OperationCanceledException) when (stopped is not null && !cancellationToken.IsCancellationRequested)
        {
            // Stopped on purpose above; say why below.
        }
        finally
        {
            Flush();
            if (answered > 0) KeepSpeed(id, work.Revision, watch.Elapsed.TotalMilliseconds / answered);
        }

        await onEvent("done", new
        {
            counts = new { answered, failed },
            stopped = stopped is not null,
            errorKind = stopped?.Kind,
            message = stopped?.Message,
            elapsedMs = watch.ElapsedMilliseconds
        });
    }

    private void Keep(string id, int revision, Dictionary<int, Dictionary<string, AskAnswer>> batch)
    {
        lock (_gate)
        {
            if (folder.Load<AskWork>(id) is not { } work || work.Revision != revision) return; // Deleted, reread, or edited meanwhile.
            var all = AllAnswers(id);
            foreach (var (row, answers) in batch)
            {
                if (!all.TryGetValue(row, out var existing)) all[row] = existing = [];
                foreach (var (name, answer) in answers)
                {
                    foreach (var prior in existing.Keys.Where(k => k.Equals(name, StringComparison.OrdinalIgnoreCase) && !k.Equals(name, StringComparison.Ordinal)).ToList())
                    {
                        existing.Remove(prior);
                    }

                    existing[name] = answer;
                }
            }

            folder.Save(id, all, AnswersFile);
        }
    }

    private void KeepSpeed(string id, int revision, double msPerRow)
    {
        lock (_gate)
        {
            if (folder.Load<AskWork>(id) is not { } work || work.Revision != revision) return;
            work.MsPerRow = msPerRow;
            work.UpdatedAt = DateTimeOffset.Now;
            folder.Save(id, work);
        }
    }

    private async Task<Dictionary<string, AskAnswer>> AskRowAsync(
        AskWork work, Dictionary<string, object?> row, List<DecisionQuestionDef> questions, string sent, string mode, CancellationToken cancellationToken)
    {
        var document = work.Kind == "documents" && work.SendColumns.Contains(TableReader.ContentColumn, StringComparer.OrdinalIgnoreCase);
        var sentLengths = SentTexts(work, row).Select(t => t.Length).ToList();
        var longest = sentLengths.Count > 0 ? sentLengths.Max() : 0;
        var total = sentLengths.Sum();
        for (var limit = MaxTextPerValue; ;)
        {
            try
            {
                if (document) return await AskDocumentAsync(work, row, questions, sent, limit, mode, cancellationToken);
                var (kind, text) = ContextOf(work, row, limit);
                var answers = await JudgeAsync(kind, text, questions, mode, cancellationToken);
                return questions.ToDictionary(q => q.Name, q => ToAnswer(q, answers, sent, longest > limit ? limit : null));
            }
            catch (DecisionBackendException ex) when (limit > MinTextPerValue && IsTooLong(ex, limit)
                && (ex.ErrorKind == "tooLarge" ? (total > MinTextPerValue || longest > MinTextPerValue) : (longest > limit / 2 || total > limit / 2)))
            {
                var next = ex.ErrorKind == "tooLarge" && longest < limit && total > MinTextPerValue
                    ? Math.Min(limit / 2, Math.Max(MinTextPerValue, longest / 2))
                    : limit / 2;
                limit = Math.Max(MinTextPerValue, next);
            }
        }
    }

    /// <summary>Engines count in tokens and differ in how much they take. Some only say that the request is not valid.</summary>
    internal static bool IsTooLong(DecisionBackendException ex, int limit) =>
        ex.ErrorKind == "tooLarge" || ex.ErrorKind == "invalidRequest" && limit > OldTextPerValue;

    private async Task<IReadOnlyList<DecisionAnswerDto>> JudgeAsync(
        string kind, string text, List<DecisionQuestionDef> questions, string mode, CancellationToken cancellationToken) =>
        (await WhenBusyAgainAsync(() => decisions.ExecuteAdhocAsync(kind, text, questions, mode, null, 30000, cancellationToken), cancellationToken)).Answers;

    internal static async Task<T> WhenBusyAgainAsync<T>(Func<Task<T>> ask, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await ask();
            }
            // Long texts sent side by side make the engine say it is overloaded; a little later it takes them.
            catch (DecisionBackendException ex) when (ex.ErrorKind is "rateLimited" && attempt < 3 || ex.ErrorKind is "overloaded" && attempt < 5)
            {
                await Task.Delay(Math.Clamp(ex.RetryAfterMs ?? 1000 * (attempt + 1), 200, 15000), cancellationToken);
            }
        }
    }

    private static IEnumerable<string> SentTexts(AskWork work, Dictionary<string, object?> row) =>
        work.SendColumns.Select(c => RecordTemplateRenderer.FormatValue(row.GetValueOrDefault(c)));

    private static int Longest(AskWork work, Dictionary<string, object?> row) => SentTexts(work, row).Max(t => t.Length);

    /// <summary>What leaves this PC for one row: the chosen columns and nothing else.</summary>
    private static (string Kind, string Text) ContextOf(AskWork work, Dictionary<string, object?> row, int limit = MaxTextPerValue)
    {
        object? Cut(string column) => row.GetValueOrDefault(column) is { } value && RecordTemplateRenderer.FormatValue(value) is var text && text.Length > limit
            ? text[..limit]
            : row.GetValueOrDefault(column);

        if (work.Kind == "documents")
        {
            var parts = new[] { TableReader.FileNameColumn, TableReader.ContentColumn }
                .Where(c => work.SendColumns.Contains(c, StringComparer.OrdinalIgnoreCase))
                .Select(c => RecordTemplateRenderer.FormatValue(Cut(c)));
            return ("text", string.Join("\n\n", parts));
        }

        return ("json", JsonSerializer.Serialize(work.SendColumns.ToDictionary(c => c, Cut), WorkFolder.Json));
    }

    internal static AskAnswer ToAnswer(DecisionQuestionDef q, IReadOnlyList<DecisionAnswerDto> answers, string sent, int? cutAt)
    {
        var a = answers.FirstOrDefault(x => x.Name.Equals(q.Name, StringComparison.OrdinalIgnoreCase));
        var kind = a?.Kind.ToLowerInvariant();
        var answer = new AskAnswer { Kind = q.Kind.ToLowerInvariant(), Question = Fingerprint(q), Sent = sent, CutAt = cutAt };
        if (a is null || kind == "refused")
        {
            answer.Kind = "refused";
            answer.Reason = a?.Reason;
            return answer;
        }

        var top = a.Probabilities is { Count: > 0 } probabilities ? probabilities.MaxBy(p => p.Value) : default;
        answer.Probability = a.Probability;
        answer.Value = answer.Kind switch { "choice" => a.Value ?? top.Key, "score" => a.Level ?? a.Value ?? top.Key, _ => null };
        answer.Score = a.Score;
        answer.Confidence = answer.Kind == "boolean" ? AnswerMetrics.Confidence(a)
            : a.Probabilities is { Count: > 0 } ? top.Value : a.Confidence;
        answer.Probabilities = a.Probabilities is null ? null : new(a.Probabilities);
        if (answer.Kind == "boolean" ? answer.Probability is null : answer.Value is null) answer.Kind = "refused";
        answer.Unread = cutAt is not null && SaysNotThere(q, answer);
        return answer;
    }

    private static bool IsJapanese(string? lang) => lang?.StartsWith("ja", StringComparison.OrdinalIgnoreCase) == true;
}
