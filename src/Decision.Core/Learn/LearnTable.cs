using System.Text;
using System.Text.RegularExpressions;
using Decision.Core.Work;

namespace Decision.Core.Learn;

public sealed record LearnColumn(string Name, string Sample, int Filled, int Kinds, bool Personal, string? Leak, bool Usable, bool Suggested, bool CanDecide);

public sealed record LearnClass(string Label, int Count);

public sealed record LearnSplit(List<int> Examples, List<int> Test, List<LearnClass> Classes, int Duplicates, int EmptyDecision);

/// <summary>Reading a judged list: which column holds the decision, which may be shown to the AI, and which rows measure.</summary>
public static partial class LearnTable
{
    public const int MaxKinds = 12;
    public const int ExamplesPerKind = 8;
    public const int MaxExamples = 40;
    public const int MaxTest = 200;
    public const int MinTest = 10;
    public const int FewTest = 30;
    private const int Seed = 20240101;

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    // Columns written while or after deciding: they tell the answer, and a new row does not have them yet.
    [GeneratedRegex(@"理由|担当|対応者|対応内容|対応日|承認者|承認日|判断者|判定者|コメント|備考|回答|処理|結果|ステータス|reason|approv|assignee|comment|result|status|resolution", RegexOptions.IgnoreCase)]
    private static partial Regex AfterwardsName();

    [GeneratedRegex(@"対応|判断|判定|結果|承認|区分|分類|優先|可否|decision|result|status|category|label", RegexOptions.IgnoreCase)]
    private static partial Regex DecisionName();

    [GeneratedRegex(@"番号|No\.?$|\bid\b|^ID", RegexOptions.IgnoreCase)]
    private static partial Regex NumberName();

    /// <summary>The same decision written two ways ("承認" and "承認 ", full and half width) is one kind.</summary>
    public static string Fold(string? value) =>
        Spaces().Replace((value ?? string.Empty).Normalize(NormalizationForm.FormKC), " ").Trim().ToUpperInvariant();

    private static string Value(IReadOnlyDictionary<string, string> row, string column) => row.GetValueOrDefault(column) ?? string.Empty;

    public static string? GuessDecisionColumn(LearnRows table)
    {
        string? best = null;
        var bestScore = -1;
        for (var i = 0; i < table.Columns.Count; i++)
        {
            var column = table.Columns[i];
            if (!CanDecide(table, column)) continue;
            var values = table.Rows.Select(r => Value(r, column).Trim()).Where(v => v.Length > 0).ToList();
            if (values.Count < table.Rows.Count * 0.8 || values.Average(v => v.Length) > 30) continue;
            var score = i + (DecisionName().IsMatch(column) ? table.Columns.Count : 0);
            if (score > bestScore) (best, bestScore) = (column, score);
        }

        return best;
    }

    public static bool CanDecide(LearnRows table, string column)
    {
        var kinds = table.Rows.Select(r => Fold(Value(r, column))).Where(v => v.Length > 0).Distinct().Take(MaxKinds + 1).Count();
        return kinds is >= 2 and <= MaxKinds;
    }

    public static List<LearnColumn> Columns(LearnRows table, string? decision) => table.Columns.Select(column =>
    {
        var values = table.Rows.Select(r => Value(r, column).Trim()).ToList();
        var filled = values.Where(v => v.Length > 0).ToList();
        var kinds = filled.Select(Fold).Distinct().Count();
        var personal = PersonalData.Looks(column, filled);
        var leak = column == decision || decision is null ? null
            : AfterwardsName().IsMatch(column) ? "name"
            : Tells(table, column, decision) ? "match" : null;
        // { } would not survive the template the saved rule fills in; "_" names are the app's own fields.
        var usable = column != decision && filled.Count > 0 && column.IndexOfAny(['{', '}']) < 0 && !column.StartsWith('_');
        var serial = NumberName().IsMatch(column) && kinds == filled.Count;
        var sample = filled.FirstOrDefault() ?? string.Empty;
        return new LearnColumn(column, sample.Length > 80 ? sample[..80] : sample, filled.Count, kinds, personal, leak,
            usable, usable && !personal && leak is null && !serial, CanDecide(table, column));
    }).ToList();

    /// <summary>True when the column alone nearly gives the decision away.</summary>
    private static bool Tells(LearnRows table, string column, string decision)
    {
        var pairs = table.Rows.Select(r => (Value: Fold(Value(r, column)), Label: Fold(Value(r, decision)))).Where(p => p.Label.Length > 0).ToList();
        if (pairs.Count < 10) return false;
        var groups = pairs.GroupBy(p => p.Value).ToList();
        // Free text and numbers differ on every row, which would look like a perfect match.
        if (groups.Count < 2 || groups.Count > pairs.Count / 3) return false;
        var right = groups.Sum(g => g.GroupBy(p => p.Label).Max(l => l.Count()));
        var guess = pairs.GroupBy(p => p.Label).Max(g => g.Count());
        var purity = (double)right / pairs.Count;
        return purity >= 0.95 && right - guess >= (pairs.Count - guess) * 0.8;
    }

    /// <summary>The text the AI reads for a row. The saved pipeline fills Template with the same result.</summary>
    public static string Text(IReadOnlyDictionary<string, string> row, IReadOnlyList<string> columns) =>
        string.Join("\n", columns.Select(c => $"{c}: {Value(row, c)}"));

    public static string Template(IReadOnlyList<string> columns) => string.Join("\n", columns.Select(c => $"{c}: {{{{{c}}}}}"));

    /// <summary>
    /// Divides the rows: some of each kind to write the criteria from, others to measure them.
    /// Rows with the same text count once, so none is on both sides.
    /// </summary>
    public static LearnSplit Split(LearnRows table, string decision, IReadOnlyList<string> inputs)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var rows = new List<(int Index, string Key, string Label)>();
        int duplicates = 0, empty = 0;
        for (var i = 0; i < table.Rows.Count; i++)
        {
            var label = Value(table.Rows[i], decision).Trim();
            var content = Fold(string.Join("\u001f", inputs.Select(c => Value(table.Rows[i], c))));
            if (label.Length == 0 || content.Replace("\u001f", string.Empty).Trim().Length == 0) { empty++; continue; }
            if (!seen.Add(content)) { duplicates++; continue; }
            rows.Add((i, Fold(label), label));
        }

        var groups = rows.GroupBy(r => r.Key)
            .Select(g => (Label: g.GroupBy(r => r.Label).OrderByDescending(x => x.Count()).First().Key, Rows: g.Select(r => r.Index).ToList()))
            .OrderByDescending(g => g.Rows.Count).ThenBy(g => g.Label, StringComparer.Ordinal)
            .ToList();
        var classes = groups.Select(g => new LearnClass(g.Label, g.Rows.Count)).ToList();
        if (groups.Count is < 2 or > MaxKinds) return new([], [], classes, duplicates, empty);

        var random = new Random(Seed);
        var perKind = Math.Clamp(MaxExamples / groups.Count, 1, ExamplesPerKind);
        var examples = new List<int>();
        var rest = new List<List<int>>();
        foreach (var group in groups)
        {
            var shuffled = group.Rows.ToArray();
            random.Shuffle(shuffled);
            var take = Math.Min(perKind, Math.Max(1, shuffled.Length / 2));
            examples.AddRange(shuffled.Take(take));
            rest.Add(shuffled.Skip(take).ToList());
        }

        var shares = Shares(rest.Select(r => r.Count).ToList(), MaxTest);
        var test = rest.SelectMany((r, i) => r.Take(shares[i])).Order().ToList();
        examples.Sort();
        return new(examples, test, classes, duplicates, empty);
    }

    /// <summary>Divides limit among groups in proportion to their sizes; a group that has rows gets at least one.</summary>
    public static int[] Shares(IReadOnlyList<int> sizes, int limit)
    {
        var total = sizes.Sum();
        if (total <= limit) return [.. sizes];
        var exact = sizes.Select(s => (double)s * limit / total).ToList();
        var shares = exact.Select((e, i) => sizes[i] == 0 ? 0 : Math.Max(1, (int)e)).ToArray();
        foreach (var i in Enumerable.Range(0, sizes.Count).OrderByDescending(i => exact[i] - (int)exact[i]))
        {
            if (shares.Sum() >= limit) break;
            if (shares[i] < sizes[i]) shares[i]++;
        }

        while (shares.Sum() > limit) shares[Array.IndexOf(shares, shares.Max())]--;
        return shares;
    }
}
