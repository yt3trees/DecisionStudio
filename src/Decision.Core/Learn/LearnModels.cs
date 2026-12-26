using Decision.Core.Engine;

namespace Decision.Core.Learn;

/// <summary>A request the screen can explain: the code picks its words, the message is for logs.</summary>
public sealed class LearnException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

public sealed class LearnCreateRequest
{
    public List<QuickInputFile>? Files { get; set; }
    public string? Text { get; set; }
    /// <summary>A file under samples/, e.g. past-decisions/inquiries.csv.</summary>
    public string? Sample { get; set; }
}

public sealed class LearnColumnsRequest
{
    public string? DecisionColumn { get; set; }
    public List<string> InputColumns { get; set; } = [];
}

public sealed record LearnSheetRequest(string Sheet);

public sealed record LearnAiRequest(string? Engine, string? Model);

public sealed record LearnRunRequest(string? Mode);

public sealed record LearnMarkRequest(int Row, string? Verdict);

public sealed record LearnSaveRequest(string? Name, double Line);

public sealed class LearnKind
{
    public string Label { get; set; } = string.Empty;
    /// <summary>What can be seen in a row of this kind.</summary>
    public string Hint { get; set; } = string.Empty;
    /// <summary>The rows the AI read it from (1-based).</summary>
    public List<int> Rows { get; set; } = [];
}

public sealed class LearnCriteria
{
    public string Instructions { get; set; } = string.Empty;
    /// <summary>With two kinds, the one a "yes" stands for.</summary>
    public string? YesLabel { get; set; }
    public List<LearnKind> Kinds { get; set; } = [];
    /// <summary>"ai" or "hand".</summary>
    public string Source { get; set; } = "hand";
}

public sealed class LearnAnswer
{
    /// <summary>Null when the AI gave no answer.</summary>
    public string? Label { get; set; }
    public double Confidence { get; set; }
    public double Margin { get; set; }
    public bool Tied { get; set; }
    public string? Error { get; set; }
}

public sealed class LearnMark
{
    /// <summary>"past", "ai" or "unsure".</summary>
    public string Verdict { get; set; } = string.Empty;
    /// <summary>With "ai": the answer the person accepted. The list's own value stays as it was.</summary>
    public string? Truth { get; set; }
}

public sealed record LearnSaved(string ProfileKey, string PipelineKey, double Line, string InputFolder);

/// <summary>history/learn/&lt;id&gt;/work.json. The rows of the list are kept beside it in rows.json.</summary>
public sealed class LearnWork
{
    public string Id { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public string Name { get; set; } = string.Empty;
    public string SourceFile { get; set; } = string.Empty;
    public List<string> Sheets { get; set; } = [];
    public string? Sheet { get; set; }
    public bool Truncated { get; set; }
    public string? DecisionColumn { get; set; }
    public List<string> InputColumns { get; set; } = [];
    public List<int> Examples { get; set; } = [];
    public List<int> Test { get; set; } = [];
    public int Duplicates { get; set; }
    public int EmptyDecision { get; set; }
    public LearnCriteria? Criteria { get; set; }
    /// <summary>Goes up whenever what the AI is asked changes; answers from an older one are dropped.</summary>
    public int Revision { get; set; }
    public Dictionary<int, LearnAnswer> Answers { get; set; } = [];
    public Dictionary<int, LearnMark> Marks { get; set; } = [];
    /// <summary>Rows used to rewrite the criteria. Measuring on them would look better than it is.</summary>
    public List<int> Excluded { get; set; } = [];
    public LearnSaved? Saved { get; set; }
}

public sealed class LearnRows
{
    public List<string> Columns { get; set; } = [];
    public List<Dictionary<string, string>> Rows { get; set; } = [];
}
