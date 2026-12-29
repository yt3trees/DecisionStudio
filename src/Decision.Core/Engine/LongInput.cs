using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Decision.Core.Ask;
using Decision.Core.Copilot;
using Decision.Core.Models;

namespace Decision.Core.Engine;

/// <summary>
/// An input longer than one judgement takes, judged part by part and put together the way Ask in bulk does
/// (AskService.Merge). An answer the parts leave open becomes "refused" with one of the reasons below, so that no
/// route takes it for a sure answer.
/// </summary>
internal static class LongInput
{
    public const string PartsDisagree = "partsDisagree";
    public const string PartNotAnswered = "partNotAnswered";
    public const string NotReadToTheEnd = "notReadToTheEnd";

    private const int TimeoutMs = 30000; // The profile's own limit is meant for short inputs.
    private static readonly JsonSerializerOptions Relaxed = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    public static async Task<(DecisionBackendAskResult Result, int Parts)> AskAsync(
        IDecisionBackend backend, DecisionProfile profile, string contextKind, string contextText, bool describe, int size, string? model,
        CancellationToken cancellationToken)
    {
        // Of a JSON input, the longest text (including nested objects and arrays) is split and every part keeps the other fields.
        var json = contextKind == "json" ? ParseNode(contextText) : null;
        var longest = json is null ? null : FindLongestString(json);
        var text = json is null ? contextText : longest?.Value ?? string.Empty;
        var others = Math.Max(0, contextText.Length - text.Length - text.Count(c => c is '\n' or '\t' or '"' or '\\' or '\r'));

        for (var limit = size; ; limit /= 2)
        {
            var parts = AskService.Split(text, Math.Max(limit - others, AskService.MinTextPerValue / 2));
            try
            {
                var judged = new List<IReadOnlyList<DecisionAnswerDto>>();
                var latency = 0L;
                string? usedModel = null;
                foreach (var part in AskService.PartTexts(text, parts))
                {
                    var given = part;
                    if (json is not null && longest is not null)
                    {
                        var copy = json.DeepClone();
                        SetAtPath(copy, longest.Path, part);
                        given = copy.ToJsonString(Relaxed);
                    }
                    else if (json is not null) given = contextText;

                    var asked = await AskService.WhenBusyAgainAsync(() => backend.AskAsync(
                        contextKind, describe ? InputDescriber.Describe(profile, contextKind, given) : given,
                        profile.Questions, model, TimeoutMs, profile.Purpose, cancellationToken), cancellationToken);
                    judged.Add(asked.Answers);
                    latency += asked.LatencyMs;
                    usedModel = asked.Model;
                }

                int? cutAt = AskService.ReadUpTo(text);
                var answers = profile.Questions.Select(q => Together(q, parts, judged, cutAt)).ToList();
                return (new DecisionBackendAskResult(answers, usedModel, latency), parts.Count);
            }
            catch (DecisionBackendException ex) when (limit > AskService.MinTextPerValue && longest is not null && AskService.IsTooLong(ex, limit))
            {
            }
        }
    }

    private sealed record StringPath(IReadOnlyList<object> Path, string Value);

    private static StringPath? FindLongestString(JsonNode root)
    {
        StringPath? best = null;
        var stack = new Stack<(JsonNode Node, List<object> Path)>();
        stack.Push((root, []));
        while (stack.Count > 0)
        {
            var (node, path) = stack.Pop();
            switch (node)
            {
                case JsonObject obj:
                    foreach (var (key, child) in obj)
                    {
                        if (child is null) continue;
                        var next = new List<object>(path) { key };
                        stack.Push((child, next));
                    }
                    break;
                case JsonArray arr:
                    for (var i = 0; i < arr.Count; i++)
                    {
                        if (arr[i] is null) continue;
                        var next = new List<object>(path) { i };
                        stack.Push((arr[i]!, next));
                    }
                    break;
                case JsonValue val when val.GetValueKind() == JsonValueKind.String:
                    var s = val.GetValue<string>();
                    if (best is null || s.Length > best.Value.Length)
                    {
                        best = new StringPath(path, s);
                    }
                    break;
            }
        }

        return best;
    }

    private static void SetAtPath(JsonNode root, IReadOnlyList<object> path, string value)
    {
        if (path.Count == 0) return;
        var current = root;
        for (var i = 0; i < path.Count - 1; i++)
        {
            current = path[i] switch
            {
                string key => ((JsonObject)current)[key]!,
                int index => ((JsonArray)current)[index]!,
                _ => throw new InvalidOperationException("Invalid JSON path segment.")
            };
        }

        switch (path[^1])
        {
            case string key:
                ((JsonObject)current)[key] = value;
                break;
            case int index:
                ((JsonArray)current)[index] = value;
                break;
        }
    }

    private static DecisionAnswerDto Together(
        DecisionQuestionDef q, IReadOnlyList<(int Start, int Length)> parts, List<IReadOnlyList<DecisionAnswerDto>> judged, int? cutAt)
    {
        var merged = AskService.Merge(q, parts, judged.Select(a => AskService.ToAnswer(q, a, string.Empty, null)).ToList(), cutAt);
        if (merged.Mixed || merged.Unread)
        {
            return new DecisionAnswerDto
            {
                Kind = "refused",
                Name = q.Name,
                Reason = merged.Mixed ? PartsDisagree : cutAt is not null ? NotReadToTheEnd : PartNotAnswered
            };
        }

        return judged[merged.DecidedBy].FirstOrDefault(a => a.Name.Equals(q.Name, StringComparison.OrdinalIgnoreCase))
            ?? new DecisionAnswerDto { Kind = "refused", Name = q.Name, Reason = PartNotAnswered };
    }

    private static JsonNode? ParseNode(string text)
    {
        try { return JsonNode.Parse(text); }
        catch (JsonException) { return null; }
    }
}
