using System.Text.RegularExpressions;
using Decision.Core.Models;

namespace Decision.Core.Work;

/// <summary>What must hold for a question before it is sent to a decision model.</summary>
public static partial class QuestionCheck
{
    public const int MaxOptions = 20;

    // Words that leave the standard to the reader. 二十分 is twenty minutes, not "enough".
    [GeneratedRegex(@"(?<![一二三四五六七八九数])十分|充分|不適切|適切|適正|妥当|合理的|有利|不利|不備|無理[のがは]?な[いく]|問題[はがもの]?(?:な[いくし]|無[いくし]|あり(?:ます|ません))|きちんと|ちゃんと|しっかり|望ましい|好ましい|(?:良い|よい|いい)(?:です|でしょう)か|\b(?:in)?(?:adequate|sufficient|appropriate)(?:ly)?\b|\benough\b|\b(?:un)?(?:reasonable|reasonably|acceptable|suitable|fair|favou?rable)\b|\bproper(?:ly)?\b|\bany (?:problems?|issues?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex JudgingWord();

    // The standard is already in the question: an explanation in brackets, what counts as yes or no, or a limit in numbers.
    [GeneratedRegex(@"[(（][^()（）]{10,}[)）]|「(?:はい|いいえ)」|\b(?:yes|no)\s*(?::|if\b|when\b)|[0-9０-９][^。.?？]{0,8}?(?:以上|以下|以内|以降|以前|未満|超)|(?:at least|at most|more than|less than|within|no more than)\s+[0-9]", RegexOptions.IgnoreCase)]
    private static partial Regex Standard();

    /// <summary>
    /// The word of a yes / no question that two people may read differently while nothing says what counts as yes, or null.
    /// The decision model answers such a question confidently by a standard of its own, so "unsure" does not catch it.
    /// </summary>
    public static string? VagueWord(DecisionQuestionDef? q) =>
        q is not null && string.Equals(q.Kind, "boolean", StringComparison.OrdinalIgnoreCase)
        && string.IsNullOrWhiteSpace(q.WhenTrue) && string.IsNullOrWhiteSpace(q.WhenFalse)
        && JudgingWord().Match(q.Instructions ?? string.Empty) is { Success: true } word && !Standard().IsMatch(q.Instructions!)
            ? word.Value
            : null;

    // "Is there no problem?": here it is the yes that says nothing was found.
    [GeneratedRegex(@"(?:ありません|いません|ない|無い|なし)(?:です|でしょう)?か|\bno\s+(?!if\b|when\b)\w|\bnot\b|n't\b|\bfree of\b|\bwithout\b", RegexOptions.IgnoreCase)]
    private static partial Regex AsksForAbsence();

    // The standard written after the question speaks of "no" and "ない" too.
    [GeneratedRegex(@"[(（][^()（）]*[)）]")]
    private static partial Regex InBrackets();

    [GeneratedRegex(@"すべて|全て|全部|全項目|(?:どの|いずれの).{1,12}にも|(?<![一-龠])各(?![種自位])|それぞれ|(?:漏れ|もれ|抜け|ぬけ)なく|網羅|一貫|統一され|\b(?:all|every|each|throughout|consistent(?:ly)?)\b", RegexOptions.IgnoreCase)]
    private static partial Regex AsksForAll();

    /// <summary>Whether one place that fits does not settle the question: it asks about all of them.</summary>
    public static bool AsksAboutAll(DecisionQuestionDef q) =>
        AsksForAll().IsMatch(InBrackets().Replace(q.Instructions ?? string.Empty, " ")) || AsksForAll().IsMatch(q.WhenTrue ?? string.Empty);

    /// <summary>Whether this yes or no says that something is not in the text, which only the whole text can show.</summary>
    public static bool SaysAbsent(DecisionQuestionDef q, bool yes) => yes == AsksForAbsence().IsMatch(InBrackets().Replace(q.Instructions ?? string.Empty, " "));

    /// <summary>The first thing wrong with the questions, or null. Names must differ, ignoring case.</summary>
    public static string? FirstProblem(IReadOnlyList<DecisionQuestionDef> questions)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var q in questions)
        {
            if (Problem(q) is { } problem) return problem;
            if (!names.Add(q.Name)) return $"question name is used twice: {q.Name}";
        }

        return null;
    }

    public static string? Problem(DecisionQuestionDef? q)
    {
        if (q is null) return "question is empty";
        if (string.IsNullOrWhiteSpace(q.Name)) return "every question needs a name";
        if (string.IsNullOrWhiteSpace(q.Instructions)) return $"{q.Name}: instructions is required";
        switch ((q.Kind ?? string.Empty).ToLowerInvariant())
        {
            case "boolean":
                return null;
            case "choice":
                if (q.Options is not { Count: >= 2 and <= MaxOptions }) return $"{q.Name}: a choice needs 2 to {MaxOptions} options";
                return Distinct(q.Options.Select(o => o?.Value)) ? null : $"{q.Name}: option values must be filled in and differ";
            case "score":
                if (q.Levels is not { Count: >= 2 and <= 10 }) return $"{q.Name}: a score needs 2 to 10 levels";
                return Distinct(q.Levels.Select(l => l?.Label)) ? null : $"{q.Name}: level labels must be filled in and differ";
            default:
                return $"{q.Name}: kind must be boolean, choice or score";
        }
    }

    private static bool Distinct(IEnumerable<string?> values)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return values.All(v => !string.IsNullOrWhiteSpace(v) && seen.Add(v.Trim()));
    }
}
