using System.Text.Json.Serialization;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Work;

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

/// <summary>What the user said about one answer in a spot check. Fingerprint and Sent are the question and sent columns as they were then.</summary>
public sealed class AskMark
{
    public int Row { get; set; }
    public string Question { get; set; } = string.Empty;
    public bool Right { get; set; }
    public string Fingerprint { get; set; } = string.Empty;
    public string Sent { get; set; } = string.Empty;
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
    /// <summary>Fingerprints of vague questions the user chose to ask as they are.</summary>
    public List<string> AsIs { get; set; } = [];
    /// <summary>Time per row of the last run, for the estimate shown before sending.</summary>
    public double? MsPerRow { get; set; }
    /// <summary>How many characters of one document were judged at most when the answers were given. 0 in work saved before it was kept.</summary>
    public int TextLimit { get; set; }
    /// <summary>Raised when the rows are read again or the questions/columns to send change, so an older run cannot overwrite newer answers.</summary>
    public int Revision { get; set; }
    /// <summary>"local" (default), "ai" or "off": how images and scanned PDFs were read.</summary>
    public string? ImageReadMode { get; set; }
    /// <summary>An OCR note about how images and scanned pages were read (e.g. ocr_no_japanese_pack).</summary>
    public string? OcrWarning { get; set; }
}

public sealed record AskPart(int Start, int Length, string Kind, double? Probability, string? Value, double? Confidence);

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
    /// <summary>How many characters of a value were judged when it was longer than that. Null: all of it.</summary>
    public int? CutAt { get; set; }
    /// <summary>The answer says "not there" about a text whose end was not read. However sure the model is, a person has to look.</summary>
    public bool Unread { get; set; }
    /// <summary>The parts of a long document answer differently and no rule says which one holds for the whole.</summary>
    public bool Mixed { get; set; }
    /// <summary>What each part of a long document answered. Null when the document was judged at once.</summary>
    public List<AskPart>? Parts { get; set; }
    /// <summary>The part whose answer this is.</summary>
    public int DecidedBy { get; set; }

    [JsonInclude]
    public bool Unsure => Unread || Mixed || Kind switch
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
    /// <summary>"local" (default), "ai" or "off": how images and scanned PDFs are read.</summary>
    public string? ImageReadMode { get; set; }
    /// <summary>"claude" or "copilot" for image reading in "ai" mode.</summary>
    public string? ImageAiEngine { get; set; }
    /// <summary>The model for image reading in "ai" mode.</summary>
    public string? ImageAiModel { get; set; }
}

public sealed class AskUpdateRequest
{
    public string? Name { get; set; }
    public List<string>? SendColumns { get; set; }
    public List<DecisionQuestionDef>? Questions { get; set; }
    public Dictionary<string, string>? Labels { get; set; }
    /// <summary>Names of vague questions to ask as they are.</summary>
    public List<string>? AsIs { get; set; }
}

public sealed class AskChecklistRequest
{
    public List<AskChecklistItem>? Items { get; set; }
    public string? Text { get; set; }
    public QuickInputFile? File { get; set; }
    /// <summary>The field the text was pasted into: label, question, whenTrue or whenFalse. Empty when it was no particular one.</summary>
    public string? From { get; set; }
}

public sealed record AskChecklistItem(string? Label, string Question, string? WhenTrue = null, string? WhenFalse = null);

/// <summary>Left are the items that did not fit.</summary>
public sealed record AskChecklistResult(AskView View, int Added, List<AskChecklistItem> Left);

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
    /// <summary>The part of a long document that was searched, from 1. Null: all of it.</summary>
    public int? Part { get; set; }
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
    /// <summary>Every yes/no question: one "false" is enough.</summary>
    public const string Any = "*";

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

/// <summary>TextLimit: how many characters of one document are judged.</summary>
public sealed record AskView(AskWork Work, List<Dictionary<string, object?>>? Rows, Dictionary<int, Dictionary<string, AskAnswer>> Answers,
    List<AskFind>? Finds = null, int TextLimit = AskService.MaxTextPerDocument)
{
    /// <summary>Questions whose standard is not written, except those the user wants asked as they are.</summary>
    public List<AskVague> Vague { get; } = Work.Questions
        .Select(q => (Question: q, Word: QuestionCheck.VagueWord(q)))
        .Where(x => x.Word is not null && !Work.AsIs.Contains(AskService.Fingerprint(x.Question)))
        .Select(x => new AskVague(x.Question.Name, x.Word!))
        .ToList();
}

/// <summary>Word is the part of the question that can be read in different ways.</summary>
public sealed record AskVague(string Question, string Word);

/// <summary>Code is what the screen translates.</summary>
public sealed class AskException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}
