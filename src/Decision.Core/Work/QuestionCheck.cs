using Decision.Core.Models;

namespace Decision.Core.Work;

/// <summary>What must hold for a question before it is sent to a decision model.</summary>
public static class QuestionCheck
{
    public const int MaxOptions = 20;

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
