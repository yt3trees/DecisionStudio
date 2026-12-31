using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using Decision.Core.Copilot;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Core.Work;

namespace Decision.Core.Learn;

/// <summary>"From past decisions": a judged list becomes criteria, is measured, and is saved as a pipeline.</summary>
public sealed partial class LearnService(
    WorkFolder folder,
    DecisionExecutionService decisions,
    IPipelineAiRunner ai,
    DecisionProfileStore profiles,
    PipelineStore pipelines)
{
    private const int MaxRows = 5000;
    private const int Parallel = 4;
    private const int SameFailures = 5;
    private const int MaxTestCases = 30;
    private const int MaxDisagreements = 200;
    private const long MaxSampleBytes = 10L * 1024 * 1024;

    private readonly object _changing = new();
    private readonly ConcurrentDictionary<string, bool> _running = new();

    [GeneratedRegex(@"[\p{IsHiragana}\p{IsKatakana}\p{IsCJKUnifiedIdeographs}]")]
    private static partial Regex Japanese();

    /* ---------- Taking a list ---------- */

    public async Task<LearnWork> CreateAsync(LearnCreateRequest request, CancellationToken cancellationToken = default)
    {
        var files = request.Files?.Where(f => f is not null).ToList() ?? [];
        if (!string.IsNullOrWhiteSpace(request.Text))
        {
            // Cells copied from a spreadsheet are tab separated.
            var tab = request.Text.Split('\n')[0].Contains('\t');
            files = [new() { Name = tab ? "pasted.tsv" : "pasted.csv", Data = System.Text.Encoding.UTF8.GetBytes(request.Text) }];
        }
        else if (!string.IsNullOrWhiteSpace(request.Sample))
        {
            files = [ReadSample(request.Sample)];
        }

        if (files.Count != 1) throw new LearnException("oneList", "Give one list.");
        var id = WorkFolder.NewId();
        try
        {
            var path = (await folder.StageAsync(id, files, cancellationToken))[0];
            var work = new LearnWork { Id = id, CreatedAt = DateTimeOffset.Now, SourceFile = Path.GetFileName(path) };
            var rows = Load(work, path, null, cancellationToken);
            Prepare(work, rows, LearnTable.GuessDecisionColumn(rows), null);
            folder.Save(id, rows, "rows.json");
            folder.Save(id, work);
            return work;
        }
        catch
        {
            folder.Delete(id);
            throw;
        }
    }

    private QuickInputFile ReadSample(string sample)
    {
        var root = pipelines.ResolveInputPath("samples");
        var path = Path.GetFullPath(Path.Combine(root, sample));
        if (!path.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !File.Exists(path)
            || new FileInfo(path).Length > MaxSampleBytes)
        {
            throw new LearnException("noSample", $"Sample not found: {sample}");
        }

        return new QuickInputFile { Name = Path.GetFileName(path), Data = File.ReadAllBytes(path) };
    }

    private static LearnRows Load(LearnWork work, string path, string? sheet, CancellationToken cancellationToken)
    {
        TableData table;
        try
        {
            table = TableReader.Read([path], sheet, null, MaxRows, cancellationToken);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or ArgumentException or InvalidOperationException)
        {
            throw new LearnException("unreadable", ex.Message);
        }

        if (table.Kind != "table") throw new LearnException("notAList", "The file is not a list with columns.");
        if (table.Rows.Count == 0 || table.Columns.Count < 2) throw new LearnException("emptyList", "The list needs at least two columns and one row.");
        work.Name = table.Name;
        work.Sheets = table.Sheets;
        work.Sheet = table.Sheet;
        work.Truncated = table.Truncated;
        return new LearnRows
        {
            Columns = table.Columns,
            Rows = table.Rows.Select(r => table.Columns.ToDictionary(c => c, c => RecordTemplateRenderer.FormatValue(r.GetValueOrDefault(c)))).ToList()
        };
    }

    /// <summary>Sets the columns and divides the rows. Everything measured before is dropped.</summary>
    private static void Prepare(LearnWork work, LearnRows rows, string? decision, IReadOnlyList<string>? inputs)
    {
        var usable = LearnTable.Columns(rows, decision);
        var chosen = inputs is null
            ? usable.Where(c => c.Suggested).Select(c => c.Name).ToList()
            : usable.Where(c => c.Usable && inputs.Contains(c.Name)).Select(c => c.Name).ToList();
        var sameDecision = decision == work.DecisionColumn;
        work.DecisionColumn = decision;
        work.InputColumns = chosen;
        var split = decision is null || chosen.Count == 0 ? new LearnSplit([], [], [], 0, 0) : LearnTable.Split(rows, decision, chosen);
        (work.Examples, work.Test, work.Duplicates, work.EmptyDecision) = (split.Examples, split.Test, split.Duplicates, split.EmptyDecision);
        if (!sameDecision)
        {
            work.Criteria = null;
            work.Excluded = [];
        }
        // Rows already used to rewrite the criteria must not come back as measured or example rows.
        // Answers are cleared below, so marks from the previous run no longer apply either.
        work.Examples = work.Examples.Except(work.Excluded).ToList();
        work.Test = work.Test.Except(work.Excluded).ToList();
        work.Marks = [];
        work.Revision++;
        work.Answers = [];
    }

    public (LearnWork Work, LearnRows Rows) Get(string id)
    {
        lock (_changing)
        {
            var work = folder.Load<LearnWork>(id) ?? throw new FileNotFoundException($"Not found: {id}");
            var rows = folder.Load<LearnRows>(id, "rows.json") ?? throw new FileNotFoundException($"Not found: {id}");
            return (work, rows);
        }
    }

    public IEnumerable<LearnWork> List() => folder.Ids().Select(TryLoad).OfType<LearnWork>().Take(20);

    private LearnWork? TryLoad(string id)
    {
        try { return folder.Load<LearnWork>(id); }
        catch (Exception ex) when (ex is System.Text.Json.JsonException or IOException) { return null; } // One broken folder must not hide the rest.
    }

    public bool Delete(string id) => !_running.ContainsKey(id) && folder.Delete(id);

    private LearnWork Change(string id, Action<LearnWork, LearnRows> change)
    {
        lock (_changing)
        {
            var (work, rows) = Get(id);
            change(work, rows);
            folder.Save(id, work);
            return work;
        }
    }

    public LearnWork SetColumns(string id, LearnColumnsRequest request) => Change(id, (work, rows) =>
    {
        var decision = request.DecisionColumn is { Length: > 0 } d && rows.Columns.Contains(d) ? d : null;
        // A new decision column starts from the suggested columns.
        Prepare(work, rows, decision, decision == work.DecisionColumn ? request.InputColumns : null);
    });

    public LearnWork SetSheet(string id, string sheet, CancellationToken cancellationToken = default) => Change(id, (work, rows) =>
    {
        if (!work.Sheets.Contains(sheet)) throw new LearnException("noSheet", $"No such sheet: {sheet}");
        var path = Path.Combine(folder.PathOf(id), "files", work.SourceFile);
        var read = Load(work, path, sheet, cancellationToken);
        (rows.Columns, rows.Rows) = (read.Columns, read.Rows);
        work.DecisionColumn = null;
        Prepare(work, rows, LearnTable.GuessDecisionColumn(rows), null);
        folder.Save(id, rows, "rows.json");
    });

    /* ---------- Criteria ---------- */

    public static List<LearnClass> Classes(LearnWork work, LearnRows rows) =>
        work.DecisionColumn is null || work.InputColumns.Count == 0 ? [] : LearnTable.Split(rows, work.DecisionColumn, work.InputColumns).Classes;

    private static List<string> Labels(LearnWork work, LearnRows rows)
    {
        var labels = Classes(work, rows).Select(c => c.Label).ToList();
        if (labels.Count is < 2 or > LearnTable.MaxKinds) throw new LearnException("kinds", "The decision column needs 2 to 12 kinds.");
        return labels;
    }

    /// <summary>Stores criteria. A changed question drops the answers, and rows marked "the past was right" stop counting.</summary>
    private static void Apply(LearnWork work, LearnCriteria criteria)
    {
        static string Asked(LearnCriteria? c) => c is null ? string.Empty
            : string.Join("\u001f", new[] { c.Instructions, c.YesLabel }.Concat(c.Kinds.Select(k => k.Label + "\u001e" + k.Hint)));
        var changed = Asked(work.Criteria) != Asked(criteria);
        work.Criteria = criteria;
        if (!changed) return;
        work.Revision++;
        work.Answers = [];
        var used = work.Marks.Where(m => m.Value.Verdict == "past").Select(m => m.Key).ToList();
        work.Excluded = work.Excluded.Union(used).Order().ToList();
        work.Test = work.Test.Except(work.Excluded).ToList();
        foreach (var row in used) work.Marks.Remove(row);
    }

    public LearnWork SaveCriteria(string id, LearnCriteria criteria) => Change(id, (work, rows) =>
    {
        var labels = Labels(work, rows);
        var before = work.Criteria;
        Apply(work, new LearnCriteria
        {
            Source = criteria.Source == "ai" ? "ai" : "hand",
            Instructions = (criteria.Instructions ?? string.Empty).Trim(),
            YesLabel = labels.Count == 2 && labels.Contains(criteria.YesLabel ?? string.Empty) ? criteria.YesLabel : null,
            Kinds = labels.Select(label =>
            {
                var given = criteria.Kinds?.FirstOrDefault(k => k?.Label == label);
                var old = before?.Kinds.FirstOrDefault(k => k.Label == label);
                var hint = (given?.Hint ?? string.Empty).Trim();
                // Rows stay as evidence only for the words they were read into.
                return new LearnKind { Label = label, Hint = hint, Rows = old?.Hint == hint ? old.Rows : [] };
            }).ToList()
        });
    });

    public Task<LearnWork> DraftAsync(string id, LearnAiRequest request, CancellationToken cancellationToken = default) =>
        WriteAsync(id, request, revise: false, cancellationToken);

    public Task<LearnWork> ReviseAsync(string id, LearnAiRequest request, CancellationToken cancellationToken = default) =>
        WriteAsync(id, request, revise: true, cancellationToken);

    private async Task<LearnWork> WriteAsync(string id, LearnAiRequest request, bool revise, CancellationToken cancellationToken)
    {
        var (work, rows) = Get(id);
        var labels = Labels(work, rows);
        if (!PipelineAiEngines.IsKnown(request.Engine)) throw new LearnException("noAi", "No AI that writes text was chosen.");
        var missed = work.Marks.Where(m => m.Value.Verdict == "past").Select(m => m.Key).Order().ToList();
        if (revise && (work.Criteria is null || missed.Count == 0)) throw new LearnException("nothingToFix", "No row is marked as decided correctly in the past.");
        var result = await ai.RunAsync(request.Engine!, new PipelineAiRequest
        {
            Prompt = revise ? LearnRules.RevisePrompt(rows, work, labels, missed) : LearnRules.DraftPrompt(rows, work, labels),
            SystemPrompt = LearnRules.WritingSystemPrompt,
            Model = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model,
            WorkDirectory = folder.PathOf(id),
            MaxTurns = 3,
            TimeoutSec = 180,
            OutputSchema = LearnRules.Schema(labels)
        }, cancellationToken);
        if (!result.Success) throw new LearnException("aiFailed", result.Error ?? "The AI did not answer.");
        var shown = work.Examples.Concat(revise ? missed : []).ToHashSet();
        var criteria = LearnRules.Parse(result.StructuredJson ?? result.Text, labels, shown);
        return Change(id, (now, _) =>
        {
            // The columns or the criteria were changed while the AI was writing.
            if (now.Revision != work.Revision) throw new LearnException("changed", "The work changed while the AI was writing.");
            Apply(now, criteria);
        });
    }

    /* ---------- Measuring ---------- */

    /// <summary>Judges the measured rows that have no answer yet. Progress is told as (done, total).</summary>
    public async Task RunAsync(string id, string? mode, Func<int, int, Task> progress, CancellationToken cancellationToken = default)
    {
        if (!_running.TryAdd(id, true)) throw new LearnException("running", "This list is being checked already.");
        try
        {
            var (work, rows) = Get(id);
            var labels = Labels(work, rows);
            if (work.Criteria is null || LearnRules.Problem(work.Criteria, labels) is not null) throw new LearnException("noCriteria", "The criteria are not complete.");
            if (work.Test.Count < LearnTable.MinTest) throw new LearnException("fewRows", "At least 10 rows are needed to check the criteria.");
            var question = LearnRules.Question(work.Criteria, labels);
            if (QuestionCheck.Problem(question) is { } problem) throw new LearnException("noCriteria", problem);
            var todo = work.Test.Where(i => work.Answers.GetValueOrDefault(i) is null or { Error: not null }).ToList();
            var total = work.Test.Count;
            var done = total - todo.Count;
            await progress(done, total);

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var pending = new List<Task<(int Row, LearnAnswer Answer, string? Kind)>>();
            var next = 0;
            var failures = 0;
            string? lastKind = null;
            while (next < todo.Count || pending.Count > 0)
            {
                while (next < todo.Count && pending.Count < Parallel)
                {
                    var row = todo[next++];
                    pending.Add(AskAsync(row, LearnTable.Text(rows.Rows[row], work.InputColumns), question, work.Criteria, labels, mode, stop.Token));
                }

                var finished = await Task.WhenAny(pending);
                pending.Remove(finished);
                var (index, answer, kind) = await finished;
                Change(id, (now, _) =>
                {
                    if (now.Revision != work.Revision) throw new LearnException("changed", "The criteria changed while checking.");
                    now.Answers[index] = answer;
                });
                await progress(++done, total);
                failures = kind is null ? 0 : kind == lastKind ? failures + 1 : 1;
                lastKind = kind;
                if (failures >= SameFailures)
                {
                    await stop.CancelAsync();
                    throw new LearnException("failing", answer.Error ?? "The decision AI keeps failing.");
                }
            }
        }
        finally
        {
            _running.TryRemove(id, out _);
        }
    }

    private async Task<(int, LearnAnswer, string?)> AskAsync(int row, string text, DecisionQuestionDef question, LearnCriteria criteria,
        List<string> labels, string? mode, CancellationToken cancellationToken)
    {
        try
        {
            var result = await decisions.ExecuteAdhocAsync("text", text, [question],
                string.Equals(mode, "mock", StringComparison.OrdinalIgnoreCase) ? "mock" : "live", null, 30000, cancellationToken);
            var given = result.Answers.FirstOrDefault(a => a.Name == question.Name);
            var label = LearnRules.Predicted(given, criteria, labels);
            return (row, label is null
                ? new LearnAnswer()
                : new LearnAnswer
                {
                    Label = label,
                    Confidence = AnswerMetrics.Confidence(given!) ?? 0,
                    Margin = AnswerMetrics.Margin(given!) ?? 0,
                    Tied = given!.Tied
                }, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
        {
            return (row, new LearnAnswer { Error = ex.Message }, (ex as DecisionBackendException)?.ErrorKind ?? ex.GetType().Name);
        }
    }

    public static string Truth(LearnWork work, LearnRows rows, int row) =>
        work.Marks.GetValueOrDefault(row) is { Verdict: "ai", Truth: { } accepted } ? accepted : rows.Rows[row][work.DecisionColumn!].Trim();

    public static List<LearnScore> Scores(LearnWork work, LearnRows rows) =>
        work.Test.Where(work.Answers.ContainsKey).Select(i => new LearnScore(Truth(work, rows, i), work.Answers[i])).ToList();

    public LearnWork Mark(string id, int row, string? verdict) => Change(id, (work, _) =>
    {
        if (!work.Answers.TryGetValue(row, out var answer) || !work.Test.Contains(row)) throw new LearnException("noRow", "That row has no answer.");
        switch (verdict)
        {
            case null or "": work.Marks.Remove(row); break;
            case "past" or "unsure": work.Marks[row] = new() { Verdict = verdict }; break;
            case "ai" when answer.Label is not null: work.Marks[row] = new() { Verdict = "ai", Truth = answer.Label }; break;
            default: throw new LearnException("noRow", "Unknown verdict.");
        }
    });

    /* ---------- The screen's view ---------- */

    public object View(string id)
    {
        var (work, rows) = Get(id);
        var classes = Classes(work, rows);
        var labels = classes.Select(c => c.Label).ToList();
        var scores = work.DecisionColumn is null ? [] : Scores(work, rows);
        var lines = scores.Count == 0 ? [] : LearnMath.Lines(scores, labels);
        Dictionary<string, string> Shown(int i) => work.InputColumns.ToDictionary(c => c, c => rows.Rows[i].GetValueOrDefault(c) ?? string.Empty);
        return new
        {
            id = work.Id,
            name = work.Name,
            sheets = work.Sheets,
            sheet = work.Sheet,
            rowCount = rows.Rows.Count,
            truncated = work.Truncated,
            columns = LearnTable.Columns(rows, work.DecisionColumn),
            decisionColumn = work.DecisionColumn,
            inputColumns = work.InputColumns,
            classes,
            examples = work.Examples.Count,
            test = work.Test.Count,
            excluded = work.Excluded.Count,
            duplicates = work.Duplicates,
            emptyDecision = work.EmptyDecision,
            criteria = work.Criteria is null ? null : new
            {
                work.Criteria.Instructions,
                work.Criteria.YesLabel,
                work.Criteria.Source,
                complete = LearnRules.Problem(work.Criteria, labels) is null,
                kinds = work.Criteria.Kinds.Select(k => new
                {
                    k.Label,
                    k.Hint,
                    evidence = k.Rows.Where(n => n >= 1 && n <= rows.Rows.Count).Select(n => new { no = n, values = Shown(n - 1) })
                })
            },
            answered = work.Test.Count(work.Answers.ContainsKey),
            errors = work.Test.Count(i => work.Answers.GetValueOrDefault(i)?.Error is not null),
            running = _running.ContainsKey(id),
            lines,
            recommended = LearnMath.Recommended(lines),
            disagreements = work.DecisionColumn is null ? [] : work.Test
                .Where(i => work.Answers.GetValueOrDefault(i) is { Label: not null } a && !LearnMath.Same(a.Label, rows.Rows[i][work.DecisionColumn]))
                .OrderByDescending(i => work.Answers[i].Confidence)
                .Take(MaxDisagreements)
                .Select(i => new
                {
                    row = i,
                    values = Shown(i),
                    past = rows.Rows[i][work.DecisionColumn!].Trim(),
                    ai = work.Answers[i].Label,
                    confidence = work.Answers[i].Confidence,
                    verdict = work.Marks.GetValueOrDefault(i)?.Verdict
                }),
            marked = work.Marks.Count(m => m.Value.Verdict == "past"),
            saved = work.Saved
        };
    }

    /* ---------- Saving ---------- */

    public LearnSaved Save(string id, LearnSaveRequest request)
    {
        lock (_changing)
        {
            var (work, rows) = Get(id);
            var labels = Labels(work, rows);
            var name = (request.Name ?? string.Empty).Trim();
            if (name.Length is 0 or > 60) throw new LearnException("name", "Give a name of 1 to 60 characters.");
            if (work.Criteria is null || LearnRules.Problem(work.Criteria, labels) is not null) throw new LearnException("noCriteria", "The criteria are not complete.");
            if (work.Test.Count == 0 || !work.Test.All(work.Answers.ContainsKey)) throw new LearnException("notChecked", "Check the criteria first.");
            if (!double.IsFinite(request.Line) || request.Line < 0 || request.Line > LearnMath.TrustNothing) throw new LearnException("line", "Choose how much to hand over.");

            var japanese = Japanese().IsMatch(name + work.Criteria.Instructions);
            var slug = Slug(name);
            var inbox = Path.Combine(Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(pipelines.RootDirectory))!, "inbox");
            var key = slug;
            for (var n = 2; profiles.GetProfile(key) is not null || pipelines.GetPipeline(key) is not null || Path.Exists(Path.Combine(inbox, key)); n++)
            {
                key = $"{slug}-{n}";
            }

            var profile = LearnRules.Profile(name, work.Criteria, labels, request.Line, japanese);
            profile.Id = key;
            var suite = new DecisionTestSuite { ProfileId = key, Cases = TestCases(work, rows, labels, request.Line) };
            Directory.CreateDirectory(Path.Combine(inbox, key));
            var savedProfile = profiles.SaveProfile(key, profile, suite);
            var pipeline = new PipelineDefinition
            {
                Id = key,
                Name = name,
                Description = profile.Description,
                ProfileKey = savedProfile.ProfileKey,
                Input = new PipelineInputConfig
                {
                    SourceType = "folder",
                    FolderPath = "inbox/" + key,
                    SearchPattern = "*.csv;*.xlsx;*.xlsm",
                    ExcludePattern = "~$*;.DS_Store;._*;*.icloud",
                    ExpandStructuredFiles = true,
                    MaxRecords = MaxRows
                },
                Preprocess = new PipelinePreprocessConfig { ContextKind = "text", ContextTemplate = LearnTable.Template(work.InputColumns) },
                TableConfig = new PipelineTableConfig { PinnedColumns = work.InputColumns.TakeLast(1).Select(c => "in:" + c).ToList() }
            };
            var savedPipeline = pipelines.SavePipeline(key, pipeline);
            work.Saved = new LearnSaved(savedProfile.ProfileKey, savedPipeline.PipelineKey, request.Line, "inbox/" + key);
            folder.Save(id, work);
            return work.Saved;
        }
    }

    private static string Slug(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var slug = string.Concat(name.Select(c => invalid.Contains(c) || c is '/' or '\\' or '.' or ':' || char.IsWhiteSpace(c) ? '-' : c)).Trim('-');
        // "CON" and friends cannot be file names on Windows.
        return slug.Length == 0 || Regex.IsMatch(slug, "^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])$", RegexOptions.IgnoreCase) ? "past-decisions-" + slug : slug;
    }

    /// <summary>Up to 30 measured rows, the same number of each kind as far as they go, expecting what the person decided (or unsure when the line trusts nothing).</summary>
    private static List<DecisionTestCase> TestCases(LearnWork work, LearnRows rows, List<string> labels, double line)
    {
        var groups = labels.Select(label => new Queue<int>(work.Test.Where(i => LearnMath.Same(Truth(work, rows, i), label)))).ToList();
        var chosen = new List<(int Row, int Kind)>();
        while (chosen.Count < MaxTestCases && groups.Any(g => g.Count > 0))
        {
            for (var k = 0; k < groups.Count && chosen.Count < MaxTestCases; k++)
            {
                if (groups[k].Count > 0) chosen.Add((groups[k].Dequeue(), k));
            }
        }

        return chosen.OrderBy(c => c.Row).Select(c =>
        {
            var label = labels[c.Kind];
            var delegated = LearnMath.Delegated(new LearnAnswer { Label = label, Confidence = 1, Margin = 1 }, line);
            return new DecisionTestCase
            {
                Id = $"row-{c.Row + 1}",
                Name = $"#{c.Row + 1} {label}",
                ContextKind = "text",
                ContextText = LearnTable.Text(rows.Rows[c.Row], work.InputColumns),
                ExpectedRoute = delegated ? LearnRules.RouteId(c.Kind) : LearnRules.UnsureRoute,
                MockAnswers = [LearnRules.MockAnswer(work.Criteria!, labels, label)]
            };
        }).ToList();
    }
}
