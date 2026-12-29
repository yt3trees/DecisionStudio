using System.Text.RegularExpressions;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Work;

namespace Decision.Core.Ask;

/// <summary>A document too long for one judgement: judged part by part, and the parts put together into one answer.</summary>
public sealed partial class AskService
{
    /// <summary>What is judged of one document in all. The rest is left out and said so.</summary>
    public const int MaxTextPerDocument = 640_000;
    private const int PartOverlap = 2000; // A clause cut in two is whole in one of the parts.

    [GeneratedRegex("^=== .+ ===$", RegexOptions.Multiline)]
    private static partial Regex SheetHeading();

    /// <summary>Where each part starts and ends. Cut where a sheet, a paragraph or a line ends when one does near the limit.</summary>
    public static List<(int Start, int Length)> Split(string text, int size)
    {
        if (size <= 0) throw new ArgumentOutOfRangeException(nameof(size), "Size must be positive.");
        var parts = new List<(int, int)>();
        var end = Math.Min(text.Length, MaxTextPerDocument);
        var start = 0;
        while (end - start > size)
        {
            var from = start + size * 4 / 5;
            var near = text.Substring(from, start + size - from);
            var sheet = near.LastIndexOf("\n=== ", StringComparison.Ordinal);
            var paragraph = near.LastIndexOf("\n\n", StringComparison.Ordinal);
            var line = near.LastIndexOf('\n');
            var cut = sheet >= 0 ? from + sheet + 1 : paragraph >= 0 ? from + paragraph + 2 : line >= 0 ? from + line + 1 : start + size;
            parts.Add((start, cut - start));
            if (sheet >= 0)
            {
                start = Math.Max(start + 1, cut);
                continue;
            }

            var overlap = Math.Min(PartOverlap, Math.Max(0, Math.Min(cut - start - 1, size / 4)));
            if (overlap <= 1)
            {
                start = Math.Max(start + 1, cut);
                continue;
            }

            var again = text.IndexOf('\n', cut - overlap, overlap - 1);
            start = Math.Max(start + 1, again >= 0 ? again + 1 : cut - overlap);
        }

        parts.Add((start, end - start));
        return parts;
    }

    /// <summary>How far the text is judged, or null when to its end.</summary>
    internal static int? ReadUpTo(string text) =>
        text.Length > MaxTextPerDocument ? MaxTextPerDocument : DocumentText.StoppedEarly(text) ? text.Length : null;

    /// <summary>The text of each part. One that starts inside a sheet would not say which: its name is put in front.</summary>
    internal static IEnumerable<string> PartTexts(string text, IEnumerable<(int Start, int Length)> parts)
    {
        foreach (var (start, length) in parts)
        {
            var part = text.Substring(start, length);
            var sheet = part.StartsWith("=== ", StringComparison.Ordinal) ? null : SheetHeading().Matches(text[..start]).LastOrDefault()?.Value;
            yield return sheet is null ? part : $"{sheet}\n{part}";
        }
    }

    private async Task<Dictionary<string, AskAnswer>> AskDocumentAsync(
        AskWork work, Dictionary<string, object?> row, List<DecisionQuestionDef> questions, string sent, int limit, string mode, CancellationToken cancellationToken)
    {
        var text = RecordTemplateRenderer.FormatValue(row.GetValueOrDefault(TableReader.ContentColumn));
        var cutAt = ReadUpTo(text);
        var parts = Split(text, limit);
        if (parts.Count == 1)
        {
            var (kind, whole) = ContextOf(work, row, limit);
            var answers = await JudgeAsync(kind, whole, questions, mode, cancellationToken);
            return questions.ToDictionary(q => q.Name, q => ToAnswer(q, answers, sent, cutAt));
        }

        var judged = new List<IReadOnlyList<DecisionAnswerDto>>();
        foreach (var part in PartTexts(text, parts))
        {
            var given = new Dictionary<string, object?>(row, row.Comparer) { [TableReader.ContentColumn] = part };
            var (kind, context) = ContextOf(work, given, int.MaxValue);
            judged.Add(await JudgeAsync(kind, context, questions, mode, cancellationToken));
        }

        return questions.ToDictionary(q => q.Name, q => Merge(q, parts, judged.Select(a => ToAnswer(q, a, sent, null)).ToList(), cutAt));
    }

    /// <summary>
    /// "It is there" in one part settles it, however many parts do not have it. Measured on 150,000 characters: asking each
    /// part whether it concerns the question as well made the result worse, not better.
    /// </summary>
    public static AskAnswer Merge(DecisionQuestionDef q, IReadOnlyList<(int Start, int Length)> parts, IReadOnlyList<AskAnswer> answers, int? cutAt)
    {
        var given = answers.Select((a, i) => (Answer: a, Index: i)).Where(x => x.Answer.Kind != "refused").ToList();
        var from = given.Count == 0 ? (Answer: answers[0], Index: 0) : q.Kind.ToLowerInvariant() switch
        {
            "boolean" => (QuestionCheck.AsksAboutAll(q) || QuestionCheck.SaysAbsent(q, true))
                ? given.MinBy(x => x.Answer.Probability)
                : given.MaxBy(x => x.Answer.Probability),
            "choice" when given.Any(x => !IsOtherValue(x.Answer.Value!)) => given.Where(x => !IsOtherValue(x.Answer.Value!)).MaxBy(x => x.Answer.Confidence),
            "choice" => given.MinBy(x => x.Answer.Confidence), // None of the parts says it: only as sure as the least sure one.
            _ => given.MaxBy(x => x.Answer.Confidence)
        };
        var said = given.Select(x => x.Answer.Kind == "boolean" ? x.Answer.Probability >= 0.5 ? "true" : "false" : x.Answer.Value!)
            .Where(v => q.Kind.ToLowerInvariant() != "choice" || !IsOtherValue(v)).Distinct().Count();
        var a = from.Answer;
        return new AskAnswer
        {
            Kind = a.Kind,
            Probability = a.Probability,
            Value = a.Value,
            Score = a.Score,
            Confidence = a.Confidence,
            Probabilities = a.Probabilities,
            Reason = a.Reason,
            Question = a.Question,
            Sent = a.Sent,
            CutAt = cutAt,
            // A part the model would not answer was not looked at either.
            Unread = (cutAt is not null || given.Count < answers.Count) && SaysNotThere(q, a),
            Mixed = said > 1 && (a.Kind != "boolean" || QuestionCheck.AsksAboutAll(q)),
            Parts = [.. parts.Zip(answers, (p, x) => new AskPart(p.Start, p.Length, x.Kind, x.Probability, x.Value, x.Confidence))],
            DecidedBy = from.Index
        };
    }

    private static bool SaysNotThere(DecisionQuestionDef q, AskAnswer a) => a.Kind switch
    {
        "boolean" => QuestionCheck.AsksAboutAll(q)
            ? a.Probability >= 0.5
            : QuestionCheck.SaysAbsent(q, a.Probability >= 0.5),
        "choice" => IsOtherValue(a.Value!),
        _ => false
    };
}
