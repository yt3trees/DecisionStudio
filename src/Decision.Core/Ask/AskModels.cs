using System.Text.Json.Serialization;
using Decision.Core.Engine;
using Decision.Core.Models;

namespace Decision.Core.Ask;

public sealed class AskColumn
{
    public string Name { get; set; } = string.Empty;
    public string Sample { get; set; } = string.Empty;
    /// <summary>A guess from the name and the first values. Such a column is not sent until the user ticks it.</summary>
    public bool Personal { get; set; }
}

public sealed class AskProblem
{
    public string File { get; set; } = string.Empty;
    public string Code { get; set; } = string.Empty;
}

/// <summary>What the user said about one answer in a spot check. Fingerprint is the question as it was then.</summary>
public sealed class AskMark
{
    public int Row { get; set; }
    public string Question { get; set; } = string.Empty;
    public bool Right { get; set; }
    public string Fingerprint { get; set; } = string.Empty;
}

/// <summary>work.json. The rows are in rows.json and the answers in answers.json.</summary>
public sealed class AskWork
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
    /// <summary>"table" or "documents".</summary>
    public string Kind { get; set; } = "table";
    public List<AskColumn> Columns { get; set; } = [];
    public List<string> SendColumns { get; set; } = [];
    public List<DecisionQuestionDef> Questions { get; set; } = [];
    /// <summary>Short headings of the questions, by name. Kept out of the question: they are never judged.</summary>
    public Dictionary<string, string> Labels { get; set; } = [];
    public int Count { get; set; }
    public bool Truncated { get; set; }
    public List<AskProblem> Problems { get; set; } = [];
    public List<string> Sheets { get; set; } = [];
    public string? Sheet { get; set; }
    public int? HeaderRow { get; set; }
    /// <summary>A single workbook read as a list that looks like a specification: the screen offers to read it as a document.</summary>
    public bool LooksLikeDocument { get; set; }
    public List<string> Files { get; set; } = [];
    public List<AskMark> Marks { get; set; } = [];
    /// <summary>Time per row of the last run, for the estimate shown before sending.</summary>
    public double? MsPerRow { get; set; }
    /// <summary>Raised when the rows are read again, so a run that started before cannot write onto the new rows.</summary>
    public int Revision { get; set; }
}

public sealed class AskAnswer
{
    /// <summary>boolean, choice, score or refused.</summary>
    public string Kind { get; set; } = string.Empty;
    public double? Probability { get; set; }
    /// <summary>The chosen option, or the level of a score.</summary>
    public string? Value { get; set; }
    public double? Score { get; set; }
    /// <summary>Probability of the top answer.</summary>
    public double? Confidence { get; set; }
    public Dictionary<string, double>? Probabilities { get; set; }
    public string? Reason { get; set; }
    /// <summary>The question and the columns sent, as they were when this was answered.</summary>
    public string Question { get; set; } = string.Empty;
    public string Sent { get; set; } = string.Empty;

    [JsonInclude]
    public bool Unsure => Kind switch
    {
        "boolean" => Confidence is null or < AskService.SureBoolean,
        "refused" => true,
        _ => Confidence is null or < AskService.SureChoice
    };
}

public sealed class AskCreateRequest
{
    public List<QuickInputFile>? Files { get; set; }
    public string? Text { get; set; }
    public string? Sample { get; set; }
    public string? Sheet { get; set; }
    public int? HeaderRow { get; set; }
    public string? Lang { get; set; }
}

public sealed class AskUpdateRequest
{
    public string? Name { get; set; }
    public List<string>? SendColumns { get; set; }
    public List<DecisionQuestionDef>? Questions { get; set; }
    public Dictionary<string, string>? Labels { get; set; }
}

public sealed class AskChecklistRequest
{
    public string? Text { get; set; }
    public QuickInputFile? File { get; set; }
}

public sealed record AskChecklistItem(string? Label, string Question);

/// <summary>Left are the lines that did not fit.</summary>
public sealed record AskChecklistResult(AskView View, int Added, List<string> Left);

public sealed class AskFindRequest
{
    public int Row { get; set; }
    public string Question { get; set; } = string.Empty;
    public string? Engine { get; set; }
    public string? Model { get; set; }
}

/// <summary>Part of the document text, by position. Text is cut from the document.</summary>
public sealed record AskPassage(int Start, int Length, string Text);

/// <summary>What the writing AI pointed at for one cell. Fingerprint is the question as it was then.</summary>
public sealed class AskFind
{
    public int Row { get; set; }
    public string Question { get; set; } = string.Empty;
    public string Fingerprint { get; set; } = string.Empty;
    public List<AskPassage> Passages { get; set; } = [];
    public string? Note { get; set; }
}

public sealed class AskRunRequest
{
    public string Mode { get; set; } = "live";
    public int? Limit { get; set; }
    public List<int>? Rows { get; set; }
    public List<string>? Questions { get; set; }
}

public sealed class AskAiRequest
{
    public string? Id { get; set; }
    public string? Text { get; set; }
    public string? Question { get; set; }
    public string? Engine { get; set; }
    public string? Model { get; set; }
    /// <summary>"live" or "mock": asks the decision engine to pick yes/no, categories or levels before calling the writing LLM.</summary>
    public string? Mode { get; set; }
}

public sealed record AskDraft(
    DecisionQuestionDef Question,
    bool Drafted,
    bool NeedsMath,
    string? Label = null,
    string? WantedKind = null,
    string? Error = null,
    string? DraftedBy = null);

public sealed class AskReviewWhen
{
    public string Question { get; set; } = string.Empty;
    /// <summary>"true" / "false" for a yes/no question, otherwise the option or level.</summary>
    public string Answer { get; set; } = string.Empty;
}

public sealed class AskPipelineRequest
{
    public string? Name { get; set; }
    public string? FolderPath { get; set; }
    public AskReviewWhen? ReviewWhen { get; set; }
    public string? Lang { get; set; }
}

public sealed record AskPipelineResult(string PipelineKey, string ProfileKey, string FolderPath, bool WroteFile, int Tests);

public sealed record AskListItem(string Id, string Name, string Kind, int Count, int Questions, DateTimeOffset UpdatedAt);

/// <summary>TextLimit: how many characters of one value are judged.</summary>
public sealed record AskView(AskWork Work, List<Dictionary<string, object?>>? Rows, Dictionary<int, Dictionary<string, AskAnswer>> Answers,
    List<AskFind>? Finds = null, int TextLimit = AskService.MaxTextPerValue);

/// <summary>Code is what the screen translates.</summary>
public sealed class AskException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
