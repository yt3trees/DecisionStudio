using System.Text.RegularExpressions;
using Decision.Core.Chat;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Work;

namespace Decision.Core.Ask;

/// <summary>A list of items to check, one per line, added as yes / no questions in the person's own words.</summary>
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

    /// <summary>The lines of a list file: a text file as it is, otherwise the first column of a CSV or of the first sheet.</summary>
    public static string ReadChecklist(QuickInputFile file)
    {
        var data = file.Data ?? [];
        var extension = Path.GetExtension(file.Name ?? string.Empty).ToLowerInvariant();
        IEnumerable<string> lines;
        try
        {
            lines = extension switch
            {
                ".txt" => TextFileCodec.Decode(data).Text.Split('\n'),
                ".csv" => SimpleCsvParser.ParseRows(TextFileCodec.Decode(data).Text).Select(r => r.Count > 0 ? r[0] : string.Empty),
                ".xlsx" or ".xlsm" => XlsxReader.Read(new MemoryStream(data), MaxChecklistLines, 1) is [var first, ..]
                    ? first.Rows.Select(r => r.Count > 0 ? r[0] : string.Empty)
                    : [],
                _ => throw new AskException("badList", $"Not a list file: {file.Name}")
            };
            // A cell may hold line breaks; here each item is one line.
            var filled = (extension == ".txt" ? lines : lines.Select(l => l.ReplaceLineEndings(" ")))
                .Select(l => l.Trim())
                .Where(l => l.Length > 0)
                .Take(MaxChecklistLines)
                .ToList();
            return filled.Count > 0 ? string.Join('\n', filled) : throw new AskException("emptyList", "The first column is empty.");
        }
        catch (Exception ex) when (ex is not (AskException or OutOfMemoryException))
        {
            throw new AskException("unreadable", ex.Message);
        }
    }

    public AskChecklistResult AddChecklist(string id, string? text)
    {
        var items = ParseChecklist(text);
        if (items.Count == 0) throw new AskException("noQuestion", "Write the items first.");
        lock (_gate)
        {
            var work = Work(id);
            var questions = work.Questions.ToList();
            var known = questions.Select(q => q.Instructions.Trim()).ToHashSet(StringComparer.Ordinal);
            var added = 0;
            var left = new List<string>();
            var n = 1;
            foreach (var item in items)
            {
                if (!known.Add(item.Question)) continue; // Already a column.
                if (questions.Count >= MaxQuestions)
                {
                    left.Add(item.Label is null ? item.Question : $"{item.Label}: {item.Question}");
                    continue;
                }

                while (questions.Any(q => q.Name.Equals("q" + n, StringComparison.OrdinalIgnoreCase))) n++;
                var question = new DecisionQuestionDef { Kind = "boolean", Name = "q" + n, Instructions = item.Question };
                questions.Add(question);
                if (item.Label is not null) work.Labels[question.Name] = item.Label;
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
