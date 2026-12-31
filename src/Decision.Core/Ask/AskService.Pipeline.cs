using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Work;

namespace Decision.Core.Ask;

/// <summary>Taking the answers out: an Excel file, or a pipeline that asks the same every time.</summary>
public sealed partial class AskService
{
    public byte[] Export(string id, IReadOnlyList<int>? rowNumbers, IReadOnlyList<string>? columns, string? lang)
    {
        var view = Get(id);
        var work = view.Work;
        var ja = IsJapanese(lang);
        var shown = work.Columns.Select(c => c.Name)
            .Where(c => columns is not { Count: > 0 } || columns.Contains(c, StringComparer.OrdinalIgnoreCase))
            .ToList();
        var check = ja ? "確認してください" : "Please check";
        var documents = work.Kind == "documents";
        // A table of documents against items: the whole text would bury the marks (and may not fit in a cell).
        if (documents && columns is not { Count: > 0 }) shown.Remove(TableReader.ContentColumn);
        string Heading(DecisionQuestionDef q) => documents && work.Labels.TryGetValue(q.Name, out var label) ? label : q.Instructions;
        var headers = shown.Concat(work.Questions.Select(Heading)).Append(check).ToList();
        var table = new List<IReadOnlyList<object?>>();
        var sent = SentFingerprint(work);
        foreach (var i in (rowNumbers ?? Enumerable.Range(0, work.Count).ToList()).Where(i => i >= 0 && i < view.Rows!.Count))
        {
            var answers = view.Answers.GetValueOrDefault(i);
            var cells = shown.Select(c => view.Rows![i].GetValueOrDefault(c)).Select(Cell).ToList();
            cells.AddRange(work.Questions.Select(q => (object?)(documents
                ? Symbol(answers?.GetValueOrDefault(q.Name))
                : Words(answers?.GetValueOrDefault(q.Name), ja))));
            var doubts = work.Questions.Where(q => answers?.GetValueOrDefault(q.Name)?.Unsure == true
                || work.Marks.Any(m => m.Row == i && !m.Right && m.Question.Equals(q.Name, StringComparison.OrdinalIgnoreCase) && m.Fingerprint == Fingerprint(q) && m.Sent == sent));
            var notes = doubts.Select(Heading).ToList();
            var readUpTo = answers?.Values.Min(a => a.CutAt) ?? MaxTextPerDocument;
            if (documents && RecordTemplateRenderer.FormatValue(view.Rows![i].GetValueOrDefault(TableReader.ContentColumn)).Length > readUpTo)
            {
                notes.Add(ja ? $"先頭の {readUpTo:N0} 文字だけを見ています" : $"Only the first {readUpTo:N0} characters were read");
            }

            if (answers?.Values.Max(a => a.Parts?.Count) is > 1 and var count)
            {
                notes.Add(ja ? $"長いため {count} つに分けて判定" : $"Judged in {count} parts because it is long");
            }

            cells.Add(string.Join(" / ", notes));
            table.Add(cells);
        }

        return SimpleXlsxExporter.ExportTable(ja ? "回答" : "Answers", headers, table);

        static object? Cell(object? value) => value is JsonElement e ? RecordTemplateRenderer.UnwrapJsonElement(e) is var u && u is IDictionary<string, object?> or IList<object?>
            ? e.GetRawText() : u : value;
    }

    private static string Symbol(AskAnswer? a) => a switch
    {
        null => string.Empty,
        { Kind: "refused" } => "－",
        { Kind: "boolean" } => a.Unsure ? "？" : a.Probability >= 0.5 ? "○" : "×",
        _ => a.Unsure ? $"{a.Value} (？)" : a.Value ?? string.Empty
    };

    private static string Words(AskAnswer? a, bool ja) => a switch
    {
        null => string.Empty,
        { Kind: "refused" } => ja ? "答えられませんでした" : "Not answered",
        { Kind: "boolean" } => a.Probability >= 0.5 ? (ja ? "はい" : "Yes") : (ja ? "いいえ" : "No"),
        _ => a.Value ?? string.Empty
    };

    private const string DocumentPattern = "*.docx;*.docm;*.pdf;*.xlsx;*.xlsm;*.txt;*.md;*.log;*.json;*.xml;*.html;*.htm;*.eml;*.yml;*.yaml;*.csv";
    private const string ImagePattern = "*.png;*.jpg;*.jpeg;*.webp;*.bmp;*.tif;*.tiff";

    /// <summary>Files images may be read with when this work has images among its files.</summary>
    private static string DocumentPatternFor(AskWork work) =>
        work.Files.Any(f => DocumentText.IsImage(Path.GetExtension(f))) ? DocumentPattern + ";" + ImagePattern : DocumentPattern;

    public AskPipelineResult MakePipeline(string id, AskPipelineRequest request)
    {
        var view = Get(id);
        var work = view.Work;
        var ja = IsJapanese(request.Lang);
        if (work.Questions.Count == 0) throw new AskException("noQuestion", "Write a question first.");
        if (work.SendColumns.Count == 0) throw new AskException("noColumns", "No column is chosen to send.");
        // The saved pipeline writes the chosen columns into a JSON template, where braces would read as a placeholder
        // and leading underscores collide with synthetic / bookkeeping keys (_json, _source, _row, etc.).
        if (work.SendColumns.FirstOrDefault(c => c.Contains('{') || c.Contains('}')) is { } braces)
        {
            throw new AskException("badColumn", braces);
        }

        if (work.SendColumns.FirstOrDefault(c => c.TrimStart().StartsWith('_')) is { } reserved)
        {
            throw new AskException("reservedColumn", reserved);
        }

        var name = string.IsNullOrWhiteSpace(request.Name) ? Path.GetFileNameWithoutExtension(work.Name) : request.Name.Trim();
        var own = !string.IsNullOrWhiteSpace(request.FolderPath);
        if (own && !Directory.Exists(pipelines.ResolveInputPath(request.FolderPath!)))
        {
            throw new AskException("noFolder", request.FolderPath!);
        }

        string slug;
        string key;
        string folderPath;
        int testCount;
        lock (_gate)
        {
            slug = FreeSlug(name);
            key = "ask/" + slug;
            folderPath = own ? request.FolderPath!.Trim().Trim('"') : "inbox/" + slug;
            var profile = BuildProfile(work, slug, name, request.ReviewWhen, ja);
            var tests = BuildTests(view, profile);
            if (!own) WriteInbox(view, Path.Combine(DataDirectory, "inbox", slug));

            var documents = work.Kind == "documents";
            var documentPattern = DocumentPatternFor(work);
            profiles.SaveProfile(key, profile, tests);
            pipelines.SavePipeline(key, new PipelineDefinition
            {
                Id = slug,
                Name = name,
                Description = ja
                    ? $"フォルダのファイルを読んで、決めた質問に 1 件ずつ答えます。{(documents ? "" : "列の名前は変えないでください。")}"
                    : $"Reads the files in the folder and answers the same questions for each item.{(documents ? "" : " Keep the column names.")}",
                ProfileKey = key,
                Input = new PipelineInputConfig
                {
                    SourceType = "folder",
                    FolderPath = folderPath,
                    SearchPattern = documents ? documentPattern : "*.csv;*.xlsx;*.xlsm",
                    ExcludePattern = "~$*;.DS_Store;._*;*.icloud",
                    ExpandStructuredFiles = !documents, // Off, a workbook is one document.
                    MaxRecords = MaxRows,
                    MaxSizeBytes = 50L * 1024 * 1024,
                    MaxCharsPerRecord = MaxTextPerValue,
                    SplitLong = true,
                    ImageReadMode = string.IsNullOrWhiteSpace(work.ImageReadMode) ? null : work.ImageReadMode
                },
                // Only the chosen columns go into the template, so the others never reach the model.
                Preprocess = new PipelinePreprocessConfig
                {
                    ContextKind = "json",
                    ContextTemplate = "{" + string.Join(", ", work.SendColumns.Select(c => $"{JsonSerializer.Serialize(c, WorkFolder.Json)}: {{{{_value.{c}}}}}")) + "}"
                },
                // The Use side shows the same table as this screen.
                TableConfig = new PipelineTableConfig
                {
                    PinnedColumns = documents ? ["in:" + TableReader.FileNameColumn] : TellApart(view),
                    AnswerTable = documents ? "marks" : "words"
                }
            });
            testCount = tests.Cases.Count;
        }
        return new AskPipelineResult(key, key, folderPath, !own, testCount);
    }

    /// <summary>A number alone does not say what a row is about: the first column, and the sent one with the most text.</summary>
    private static List<string> TellApart(AskView view)
    {
        var text = view.Work.SendColumns.MaxBy(c => view.Rows!.Take(50).Sum(r => (r.GetValueOrDefault(c)?.ToString() ?? string.Empty).Length))!;
        return new[] { view.Work.Columns[0].Name, text }.Distinct().Select(c => "in:" + c).ToList();
    }

    private string FreeSlug(string name)
    {
        var chars = name.Select(c => char.IsLetterOrDigit(c) || c is '_' ? char.ToLowerInvariant(c) : '-').ToArray();
        var slug = string.Join('-', new string(chars).Split('-', StringSplitOptions.RemoveEmptyEntries));
        if (slug.Length > 40) slug = slug[..40].TrimEnd('-');
        if (slug.Length == 0) slug = "questions";
        // Device names such as "con" cannot be file names on Windows.
        if (System.Text.RegularExpressions.Regex.IsMatch(slug, "^(con|prn|aux|nul|com\\d|lpt\\d)$")) slug += "-1";
        var candidate = slug;
        for (var n = 2; profiles.GetProfile("ask/" + candidate) is not null || pipelines.GetPipeline("ask/" + candidate) is not null
             || Directory.Exists(Path.Combine(DataDirectory, "inbox", candidate)); n++)
        {
            candidate = $"{slug}-{n}";
        }

        return candidate;
    }

    private static DecisionProfile BuildProfile(AskWork work, string slug, string name, AskReviewWhen? when, bool ja)
    {
        // The headings of the table go along; the open work keeps its own questions as they are.
        var questions = JsonSerializer.Deserialize<List<DecisionQuestionDef>>(JsonSerializer.Serialize(work.Questions, WorkFolder.Json), WorkFolder.Json)!;
        foreach (var q in questions) q.Label = work.Labels.GetValueOrDefault(q.Name);
        var first = questions.FirstOrDefault(q => q.Kind == "boolean");
        var routes = new List<DecisionRouteDef>();

        var doubts = questions.Select(q => new DecisionRouteCondition
        {
            Question = q.Name,
            Field = "confidence",
            Operator = "lt",
            Value = q.Kind == "boolean" ? SureBoolean : SureChoice
        }).ToList();
        routes.Add(new DecisionRouteDef
        {
            Id = "unsure",
            Label = ja ? "迷ったので確認" : "Unsure, please check",
            Color = "warn",
            AgentAction = AgentActions.AskHuman,
            Description = ja ? "AI が迷った場合: 内容を見て答えを決めてください" : "When the AI is unsure: read it and decide",
            Condition = doubts.Count == 1 ? doubts[0] : new DecisionRouteCondition { Any = doubts }
        });

        // In a table of documents against items a cross is what to look at, so "yes, it is written" must not call for a check.
        if (when is null && work.Kind == "documents" && first is not null) when = new AskReviewWhen { Question = AskReviewWhen.Any, Answer = "false" };
        var asked = questions.Where(q => q.Kind == "boolean").ToList();
        if (when?.Question == AskReviewWhen.Any && asked.Count > 0)
        {
            var crosses = asked.Select(q => new DecisionRouteCondition { Question = q.Name, Operator = "lt", Value = 0.5 }).ToList();
            var documents = work.Kind == "documents";
            routes.Add(new DecisionRouteDef
            {
                Id = "check",
                Label = documents ? (ja ? "× がある" : "Has a ×") : (ja ? "「いいえ」がある" : "Has a \"no\""),
                Color = "danger",
                AgentAction = AgentActions.AskHuman,
                Description = ja ? "「いいえ」の答えが 1 つでもある場合: その質問の内容を確認してください" : "When any answer is no: check what that question asks about",
                Condition = crosses.Count == 1 ? crosses[0] : new DecisionRouteCondition { Any = crosses }
            });
        }

        var flagged = when is not null ? questions.FirstOrDefault(q => q.Name.Equals(when.Question, StringComparison.OrdinalIgnoreCase)) : first;
        var answer = when?.Answer ?? "true";
        if (flagged is not null && answer.Length > 0)
        {
            var yes = answer != "false";
            var said = flagged.Kind == "boolean" ? (yes ? (ja ? "はい" : "yes") : (ja ? "いいえ" : "no")) : answer;
            routes.Add(new DecisionRouteDef
            {
                Id = "check",
                Label = ja ? $"要確認 ({said})" : $"Check ({said})",
                Color = "danger",
                AgentAction = AgentActions.AskHuman,
                Description = ja ? $"「{flagged.Instructions}」が「{said}」の場合: 内容を確認してください" : $"When the answer to \"{flagged.Instructions}\" is {said}: check it",
                Condition = flagged.Kind == "boolean"
                    ? new DecisionRouteCondition { Question = flagged.Name, Operator = yes ? "gte" : "lt", Value = 0.5 }
                    : new DecisionRouteCondition { Question = flagged.Name, Operator = "eq", StringValue = answer }
            });
        }

        routes.Add(new DecisionRouteDef
        {
            Id = "ok",
            Label = ja ? "そのままでよい" : "Nothing to check",
            Color = "success",
            AgentAction = AgentActions.Proceed,
            Description = ja ? "確認は要りません" : "No check is needed",
            // Every question was really answered: a refused one matches no condition and must not pass as fine.
            Condition = new DecisionRouteCondition
            {
                All = questions.Select(q => new DecisionRouteCondition { Question = q.Name, Field = "confidence", Operator = "gte", Value = 0 }).ToList()
            }
        });
        routes.Add(new DecisionRouteDef
        {
            Id = "unanswered",
            Label = ja ? "答えが決まらなかったので確認" : "No clear answer, please check",
            Color = "warn",
            AgentAction = AgentActions.AskHuman,
            Description = ja ? "AI が答えなかった質問や、長い書類で部分の答えが食い違った質問がある場合: 内容を見て答えを決めてください" : "When the AI did not answer a question, or the parts of a long document disagree: read it and decide",
            Condition = new DecisionRouteCondition { IsDefault = true }
        });

        var properties = new JsonObject();
        foreach (var column in work.SendColumns)
        {
            var label = work.Kind != "documents" ? column
                : column == TableReader.FileNameColumn ? (ja ? "ファイル名" : "File name") : (ja ? "本文" : "Text");
            properties[column] = new JsonObject { ["type"] = "string", ["description"] = label };
        }

        return new DecisionProfile
        {
            Id = slug,
            Name = name,
            Description = ja ? "まとめて質問から作ったルールです" : "Made from Ask in bulk",
            ContextKind = "json",
            InputSchema = new JsonObject { ["type"] = "object", ["properties"] = properties },
            PrimaryQuestion = (first ?? questions[0]).Name,
            Threshold = 0.5,
            WarnBand = 0.2,
            Questions = questions,
            Routes = routes
        };
    }

    /// <summary>
    /// Rows the user confirmed become test cases. A row said to be wrong is left out: the right answer is not known.
    /// </summary>
    private static DecisionTestSuite BuildTests(AskView view, DecisionProfile profile)
    {
        var work = view.Work;
        var suite = new DecisionTestSuite { ProfileId = profile.Id };
        var sent = SentFingerprint(work);
        var current = work.Marks.Where(m => m.Sent == sent && work.Questions.Any(q => q.Name.Equals(m.Question, StringComparison.OrdinalIgnoreCase) && Fingerprint(q) == m.Fingerprint));
        foreach (var marks in current.GroupBy(m => m.Row).OrderBy(g => g.Key))
        {
            // Every question on the row must be confirmed as right, and the answer must come from the full text at once:
            // part-by-part or truncated single-part answers do not match the full ContextText saved in the test case.
            if (marks.Any(m => !m.Right)
                || !work.Questions.All(q => marks.Any(m => m.Right && m.Question.Equals(q.Name, StringComparison.OrdinalIgnoreCase)))
                || view.Answers.GetValueOrDefault(marks.Key) is not { } answers
                || !work.Questions.All(q => answers.TryGetValue(q.Name, out var a) && a.Kind != "refused" && a.Parts is null && a.CutAt is null))
            {
                continue;
            }

            var given = work.Questions.Select(q => answers[q.Name]).Zip(work.Questions, (a, q) => new DecisionAnswerDto
            {
                Kind = a.Kind,
                Name = q.Name,
                Probability = a.Probability,
                Value = a.Kind == "choice" ? a.Value : null,
                Level = a.Kind == "score" ? a.Value : null,
                Score = a.Score,
                Confidence = a.Kind == "boolean" ? null : a.Confidence,
                Probabilities = a.Probabilities
            }).ToList();
            // As the pipeline will read it back from a text file: every value is a string.
            var text = JsonSerializer.Serialize(work.SendColumns.ToDictionary(c => c, c => RecordTemplateRenderer.FormatValue(view.Rows![marks.Key].GetValueOrDefault(c))), WorkFolder.Json);
            suite.Cases.Add(new DecisionTestCase
            {
                Id = $"row-{marks.Key + 1}",
                Name = $"{Path.GetFileName(work.Name)} #{marks.Key + 1}",
                ContextKind = "json",
                ContextText = text,
                ExpectedRoute = RouteEvaluator.Evaluate(profile, given, null).RouteId,
                MockAnswers = given
            });
        }

        return suite;
    }

    /// <summary>
    /// Puts what was handed over where the pipeline reads: a list as a CSV file in UTF-8, a document as the file it came in.
    /// Only a document the pipeline would not pick up, or whose file is gone, is written as text.
    /// </summary>
    private void WriteInbox(AskView view, string directory)
    {
        var work = view.Work;
        Directory.CreateDirectory(directory);
        var utf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
        if (work.Kind == "documents")
        {
            var pattern = DocumentPatternFor(work).Split(';');
            foreach (var row in view.Rows!)
            {
                var file = PipelineExecutionService.SafeFileName(RecordTemplateRenderer.FormatValue(row.GetValueOrDefault(TableReader.FileNameColumn)));
                var original = Path.Combine(folder.PathOf(work.Id), "files", file);
                if (work.Files.Contains(file, StringComparer.OrdinalIgnoreCase) && File.Exists(original)
                    && (pattern.Contains("*" + Path.GetExtension(file), StringComparer.OrdinalIgnoreCase) || DocumentText.IsImage(Path.GetExtension(file))))
                {
                    File.Copy(original, PipelineExecutionService.FreePath(directory, file));
                    continue;
                }

                if (Path.GetExtension(file).ToLowerInvariant() is not (".txt" or ".md" or ".log" or ".json" or ".xml" or ".html" or ".htm" or ".eml" or ".yml" or ".yaml" or ".csv")) file += ".txt";
                File.WriteAllText(PipelineExecutionService.FreePath(directory, file), RecordTemplateRenderer.FormatValue(row.GetValueOrDefault(TableReader.ContentColumn)), utf8);
            }

            return;
        }

        static string Quote(string value) => value.IndexOfAny([',', '"', '\r', '\n']) >= 0 || value != value.Trim()
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;

        var text = new StringBuilder().AppendJoin(',', work.Columns.Select(c => Quote(c.Name))).Append("\r\n");
        foreach (var row in view.Rows!)
        {
            text.AppendJoin(',', work.Columns.Select(c => Quote(RecordTemplateRenderer.FormatValue(row.GetValueOrDefault(c.Name))))).Append("\r\n");
        }

        var stem = Path.GetFileNameWithoutExtension(PipelineExecutionService.SafeFileName(work.Name));
        File.WriteAllText(Path.Combine(directory, (stem.Length == 0 ? "list" : stem) + ".csv"), text.ToString(), utf8);
    }
}
