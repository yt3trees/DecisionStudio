using System.Text.RegularExpressions;
using Decision.Core.Chat;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Work;

namespace Decision.Core.Ask;

/// <summary>A list of items to check, added as yes / no questions in the person's own words.</summary>
public sealed partial class AskService
{
    private const int MaxLabel = 16;
    private const int MaxChecklistLines = 500;

    // The name before the colon. A sentence with its own punctuation is not a name.
    [GeneratedRegex("^\\s*(?<name>[^:：?？。]{1,200}?)\\s*[:：]\\s*(?<text>.*\\S)\\s*$")]
    private static partial Regex Named();

    public static List<AskChecklistItem> ParseChecklist(string? text) => (text ?? string.Empty)
        .Split('\n')
        .Select(line => line.Trim().TrimStart('・', '•').Trim())
        .Where(line => line.Length > 0)
        .Select(line =>
        {
            var m = Named().Match(line);
            var name = m.Groups["name"].Value;
            var rest = m.Groups["text"].Value;
            // "https://…" and "10:00" have a colon that separates no name.
            var named = m.Success && name.Length <= MaxLabel && !rest.StartsWith("//", StringComparison.Ordinal)
                && !(char.IsDigit(name[^1]) && char.IsDigit(rest[0]));
            return named ? new AskChecklistItem(name, rest) : new AskChecklistItem(null, line);
        })
        .ToList();

    // "… (はい: 上限がない、いいえ: 1か月分)" at the end of a question.
    [GeneratedRegex("^(?<q>.*\\S)\\s*[(（]\\s*(?:はい|[Yy]es)\\s*[:：]\\s*(?<yes>.+?)[\\s、,，。.;；/／]*(?:(?<![A-Za-z])(?:いいえ|[Nn]o)\\s*[:：]\\s*(?<no>.+?))?[\\s。.]*[)）]\\s*$")]
    private static partial Regex WrittenStandard();

    [GeneratedRegex("^(質問|質問文|質問内容|確認内容|チェック内容|確認すること|questions?)$", RegexOptions.IgnoreCase)]
    private static partial Regex QuestionHeader();

    [GeneratedRegex("^(観点|項目|チェック項目|確認項目|items?|check ?items?)$", RegexOptions.IgnoreCase)]
    private static partial Regex ItemHeader();

    [GeneratedRegex("^(見出し|表の見出し|短い名前|名前|項目名|heading|short name|name)$", RegexOptions.IgnoreCase)]
    private static partial Regex LabelHeader();

    [GeneratedRegex("^(「?はい|yes\\b|○|〇)", RegexOptions.IgnoreCase)]
    private static partial Regex YesHeader();

    [GeneratedRegex("^(「?いいえ|no\\b|×)", RegexOptions.IgnoreCase)]
    private static partial Regex NoHeader();

    private static readonly string[] ItemFields = ["label", "question", "whenTrue", "whenFalse"];

    /// <summary>
    /// Pasted text put into the fields of the item table: cells copied from a spreadsheet from the field pasted into onwards,
    /// otherwise one item per line, "short name: question (はい: …、いいえ: …)".
    /// </summary>
    public static List<AskChecklistItem> ReadItems(string? text, string? from = null)
    {
        text = (text ?? string.Empty).ReplaceLineEndings("\n").Trim('\n');
        var cells = text.Contains('\t')
            ? SimpleCsvParser.ParseRows(text, '\t')
            : text.Split('\n').Select(l => new List<string> { l }).ToList();
        // Pasted down a column of standards: an empty line keeps its place.
        if (from is "whenTrue" or "whenFalse")
        {
            return cells.Take(MaxChecklistLines).Select(r => from == "whenTrue"
                ? new AskChecklistItem(null, string.Empty, Cell(r, 0), Cell(r, 1))
                : new AskChecklistItem(null, string.Empty, null, Cell(r, 0))).ToList();
        }

        var filled = cells.Where(r => r.Any(c => !string.IsNullOrWhiteSpace(c))).ToList();
        var wide = filled.Any(r => r.Count > 1);
        var start = from is not null ? Math.Max(0, Array.IndexOf(ItemFields, from))
            : wide && filled.All(r => r[0].Trim().Length <= MaxLabel) ? 0 : 1;
        return Items(filled, wide ? field => Array.IndexOf(ItemFields, field) - start : field => field == "question" ? 0 : -1);
    }

    /// <summary>The items of a list file. Columns are told by their headings; without a heading for the question, the first column is it.</summary>
    public static List<AskChecklistItem> ReadItems(QuickInputFile file)
    {
        var data = file.Data ?? [];
        try
        {
            var items = Path.GetExtension(file.Name ?? string.Empty).ToLowerInvariant() switch
            {
                ".txt" => ReadItems(TextFileCodec.Decode(data).Text),
                ".csv" => Items(SimpleCsvParser.ParseRows(TextFileCodec.Decode(data).Text), FirstColumn),
                ".xlsx" or ".xlsm" => XlsxReader.Read(new MemoryStream(data), MaxChecklistLines) is [var first, ..] ? Items(first.Rows, FirstColumn) : [],
                _ => throw new AskException("badList", $"Not a list file: {file.Name}")
            };
            return items.Count > 0 ? items : throw new AskException("emptyList", "The first column is empty.");
        }
        catch (Exception ex) when (ex is not (AskException or OutOfMemoryException))
        {
            throw new AskException("unreadable", ex.Message);
        }

        static int FirstColumn(string field) => field == "question" ? 0 : -1;
    }

    /// <summary>A field holds one line, so line breaks in a cell become spaces.</summary>
    private static string? Cell(IReadOnlyList<string> row, int at) =>
        at >= 0 && at < row.Count && row[at].ReplaceLineEndings(" ").Trim() is { Length: > 0 } value ? value : null;

    private static List<AskChecklistItem> Items(IEnumerable<IReadOnlyList<string>> cells, Func<string, int> columnOf)
    {
        var rows = cells.Where(r => r.Any(c => !string.IsNullOrWhiteSpace(c))).Take(MaxChecklistLines + 1).ToList();
        if (rows.Count > 0)
        {
            var head = rows[0].Select(c => c.Trim()).ToList();
            var item = head.FindIndex(c => ItemHeader().IsMatch(c));
            var question = head.FindIndex(c => QuestionHeader().IsMatch(c));
            if (question >= 0 || item >= 0)
            {
                var label = head.FindIndex(c => LabelHeader().IsMatch(c));
                if (label < 0 && question >= 0) label = item;
                if (question < 0) question = item;
                int yes = head.FindIndex(c => YesHeader().IsMatch(c)), no = head.FindIndex(c => NoHeader().IsMatch(c));
                columnOf = field => field switch { "label" => label, "question" => question, "whenTrue" => yes, _ => no };
                rows.RemoveAt(0);
            }
        }

        var items = new List<AskChecklistItem>();
        foreach (var row in rows)
        {
            string? label = Cell(row, columnOf("label")), yes = Cell(row, columnOf("whenTrue")), no = Cell(row, columnOf("whenFalse"));
            var question = Cell(row, columnOf("question")) ?? string.Empty;
            if (label is null && ParseChecklist(question) is [var parsed]) (label, question) = (parsed.Label, parsed.Question);
            if (yes is null && no is null && WrittenStandard().Match(question) is { Success: true } m)
            {
                (question, yes) = (m.Groups["q"].Value, m.Groups["yes"].Value);
                no = m.Groups["no"].Success ? m.Groups["no"].Value : null;
            }

            if (label is not null || question.Length > 0 || yes is not null || no is not null) items.Add(new AskChecklistItem(label, question, yes, no));
        }

        return items;
    }

    public AskChecklistResult AddChecklist(string id, string? text) => AddChecklist(id, ParseChecklist(text));

    public AskChecklistResult AddChecklist(string id, IEnumerable<AskChecklistItem> given)
    {
        static string? Filled(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        var items = given.Where(i => Filled(i.Question) is not null)
            .Select(i => new AskChecklistItem(Filled(i.Label), i.Question.Trim(), Filled(i.WhenTrue), Filled(i.WhenFalse))).ToList();
        if (items.Count == 0) throw new AskException("noQuestion", "Write the items first.");
        lock (_gate)
        {
            var work = Work(id);
            var questions = work.Questions.ToList();
            var known = questions.Select(q => q.Instructions.Trim()).ToHashSet(StringComparer.Ordinal);
            var added = 0;
            var left = new List<AskChecklistItem>();
            var n = 1;
            foreach (var item in items)
            {
                if (!known.Add(item.Question)) continue; // Already a column.
                if (questions.Count >= MaxQuestions)
                {
                    left.Add(item);
                    continue;
                }

                while (questions.Any(q => q.Name.Equals("q" + n, StringComparison.OrdinalIgnoreCase))) n++;
                var question = new DecisionQuestionDef { Kind = "boolean", Name = "q" + n, Instructions = item.Question, WhenTrue = item.WhenTrue, WhenFalse = item.WhenFalse };
                questions.Add(question);
                if (item.Label is not null) work.Labels[question.Name] = item.Label.Length > MaxLabel ? item.Label[..MaxLabel] : item.Label;
                added++;
            }

            work.Questions = questions;
            work.UpdatedAt = DateTimeOffset.Now;
            folder.Save(id, work);
            return new AskChecklistResult(View(work, null, Current(work, AllAnswers(id))), added, left);
        }
    }

    /// <summary>Short names of the questions that are still there.</summary>
    private static Dictionary<string, string> LabelsFor(IEnumerable<DecisionQuestionDef> questions, Dictionary<string, string> labels)
    {
        var kept = new Dictionary<string, string>();
        foreach (var q in questions)
        {
            if (labels.GetValueOrDefault(q.Name)?.Trim() is { Length: > 0 } label)
            {
                kept[q.Name] = label.Length > MaxLabel ? label[..MaxLabel] : label;
            }
        }

        return kept;
    }
}
