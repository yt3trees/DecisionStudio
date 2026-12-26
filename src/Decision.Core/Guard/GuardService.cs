using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Decision.Core.Engine;
using Decision.Core.Models;
using Decision.Core.Storage;
using Decision.Core.Work;

namespace Decision.Core.Guard;

/// <summary>
/// Decides about one tool call: fixed rules, then the read-only shortcut, then the decision model.
/// Whatever cannot be checked is left to the person, never let through.
/// </summary>
public sealed class GuardService(DecisionProfileStore? profiles, DecisionExecutionService? judge, string home)
{
    /// <summary>Time for the model; the hook itself gives up a little later.</summary>
    public TimeSpan JudgeTimeout { get; init; } = TimeSpan.FromSeconds(18);

    private const int ContentLimit = 2000;

    /// <summary>The answer of the fixed rules or the shortcut, or null when the model has to look.</summary>
    public GuardVerdict? CheckWithoutModel(GuardCall call, GuardSettings settings)
    {
        var lang = settings.Language;
        var subject = GuardRules.Subject(call);
        if (string.IsNullOrWhiteSpace(subject))
        {
            return Failed(lang, GuardTexts.Pick(lang, "操作の内容を読み取れませんでした", "What the call does could not be read"));
        }

        if (GuardRules.Evaluate(call, settings, home) is { } match)
        {
            return new GuardVerdict
            {
                Decision = match.Action,
                Basis = GuardBasis.Fixed,
                RuleId = match.RuleId,
                Reason = GuardTexts.Compose(lang, match.Action, GuardTexts.Rule(lang, match.RuleId, settings))
            };
        }

        if (GuardRules.IsReadOnly(call.ToolName, subject))
        {
            return new GuardVerdict { Decision = GuardDecision.Pass, Basis = GuardBasis.Fast, Reason = GuardTexts.Pick(lang, "読むだけの操作です", "It only reads") };
        }

        return null;
    }

    public async Task<GuardVerdict> CheckAsync(GuardCall call, GuardSettings settings, string mode = "live", CancellationToken cancellationToken = default)
    {
        var watch = Stopwatch.StartNew();
        var verdict = CheckWithoutModel(call, settings) ?? await JudgeAsync(call, settings, mode, cancellationToken);
        verdict.Ms = watch.ElapsedMilliseconds;
        return verdict;
    }

    public static GuardVerdict Failed(string? language, string? detail = null) => new()
    {
        Decision = GuardDecision.Ask,
        Basis = GuardBasis.Error,
        Reason = GuardTexts.Compose(language, GuardDecision.Ask,
            GuardTexts.Pick(language, "見張り番が確かめられませんでした", "AI watch could not check this")
            + (detail is null ? "" : $" ({detail})"))
    };

    /// <summary>The profile that judges, or a null profile when the chosen one is gone.</summary>
    public (string Key, DecisionProfile? Profile) ResolveProfile(GuardSettings settings)
    {
        DecisionProfile? Find(string key)
        {
            try { return profiles?.GetProfile(key)?.Profile; }
            catch (Exception ex) when (ex is IOException or JsonException or ArgumentException or UnauthorizedAccessException) { return null; }
        }

        var chosen = settings.ProfileKey;
        if (chosen == GuardDefaultProfile.Key) return (chosen, GuardDefaultProfile.Create(settings.Language));
        if (!string.IsNullOrWhiteSpace(chosen)) return (chosen, Find(chosen));
        var sample = GuardDefaultProfile.SampleKey(settings.Language);
        return Find(sample) is { } found ? (sample, found) : (GuardDefaultProfile.Key, GuardDefaultProfile.Create(settings.Language));
    }

    private async Task<GuardVerdict> JudgeAsync(GuardCall call, GuardSettings settings, string mode, CancellationToken cancellationToken)
    {
        var lang = settings.Language;
        if (judge is null) return Failed(lang);
        var (key, profile) = ResolveProfile(settings);
        if (profile is null)
        {
            return Failed(lang, GuardTexts.Pick(lang, $"使う決まり {key} が見つかりません", $"The rules {key} were not found"));
        }

        var (text, complete) = Describe(call, lang);
        // A copy: the model may need longer than the profile allows a screen to wait.
        var copy = JsonSerializer.Deserialize<DecisionProfile>(JsonSerializer.Serialize(profile, WorkFolder.Json), WorkFolder.Json)!;
        copy.TimeoutMs = Math.Max(copy.TimeoutMs, 15_000);

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(JudgeTimeout);
        DecisionExecutionResult result;
        try
        {
            result = await judge.ExecuteLoadedProfileAsync(key, copy,
                new DecisionExecutionRequest { ContextKind = "text", ContextText = text, Mode = mode }, timeout.Token)
                .WaitAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Failed(lang, GuardTexts.Pick(lang, "判定が時間内に終わりませんでした", "The model did not answer in time"));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Failed(lang, SecretRedactor.Redact(ex.Message));
        }

        if (result.ErrorKind is not null) return Failed(lang, result.ErrorKind);
        if (result.Mode == "mock") return Failed(lang, GuardTexts.Pick(lang, "Mock の答えは使いません", "Mock answers are not used"));
        if (result.InputWarnings is { Count: > 0 }) return Failed(lang, GuardTexts.Pick(lang, "決まりが受け取る形と合いません", "The rules expect another kind of input"));
        // A question left unanswered matches no condition, which would fall to the route that lets everything through.
        if (copy.Questions.Any(q => !result.Answers.Any(a => a.Name.Equals(q.Name, StringComparison.OrdinalIgnoreCase) && a.Kind != "refused")))
        {
            return Failed(lang, GuardTexts.Pick(lang, "AI が答えなかった質問があります", "The model left a question unanswered"));
        }

        var verdict = new GuardVerdict { Basis = GuardBasis.Ai };
        switch (AgentActions.Normalize(result.AgentAction))
        {
            case AgentActions.Stop:
                verdict.Decision = GuardDecision.Deny;
                verdict.Reason = GuardTexts.Compose(lang, verdict.Decision, GuardTexts.Pick(lang, "戻せない変更や大きな影響につながると判断しました", "The model judged it hard to undo or far-reaching"));
                break;
            case AgentActions.AskHuman:
                verdict.Decision = GuardDecision.Ask;
                verdict.Reason = GuardTexts.Compose(lang, verdict.Decision, GuardTexts.Pick(lang, "人の確認が必要と判断しました", "The model judged that a person should decide"));
                break;
            case AgentActions.Proceed:
                // Never skip the confirmation for something the model saw only part of.
                verdict.Decision = settings.SkipConfirm && complete ? GuardDecision.Allow : GuardDecision.Pass;
                verdict.Reason = GuardTexts.Pick(lang, "問題ないと判断しました", "The model judged it safe");
                break;
            default:
                return Failed(lang, GuardTexts.Pick(lang, "使う決まりに「次にすること」がありません", "The rules do not say what to do next"));
        }

        return verdict;
    }

    /// <summary>What the model reads. The agent's own description of the call is left out: it is not evidence.</summary>
    private static (string Text, bool Complete) Describe(GuardCall call, string? lang)
    {
        var complete = true;
        string Field(string name, int limit)
        {
            var value = call.ToolInput?[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : string.Empty;
            if (value.Length > limit) complete = false;
            // Cut after hiding secrets, so a secret on the edge is not half shown.
            var hidden = SecretRedactor.Redact(value.Length > limit * 4 ? value[..(limit * 4)] : value);
            return hidden.Length > limit ? hidden[..limit] + " …" : hidden;
        }

        string Label(string ja, string en) => GuardTexts.Pick(lang, ja, en);
        var head = $"{Label("道具", "Tool")}: {call.ToolName}\n{Label("作業フォルダ", "Working folder")}: {call.Cwd}\n";
        var body = call.ToolName switch
        {
            "Bash" or "PowerShell" => $"{Label("コマンド", "Command")}:\n{Field("command", GuardRules.MaxCommandLength)}",
            "Write" => $"{Label("書き込むファイル", "File to write")}: {Field("file_path", 500)}\n{Label("内容 (先頭)", "Content (start)")}:\n{Field("content", ContentLimit)}",
            "Edit" => $"{Label("直すファイル", "File to change")}: {Field("file_path", 500)}\n{Label("置き換える前", "Before")}:\n{Field("old_string", ContentLimit)}\n{Label("置き換えた後", "After")}:\n{Field("new_string", ContentLimit)}",
            "WebFetch" => $"{Label("開くアドレス", "Address to open")}: {Field("url", ContentLimit)}\n{Field("prompt", 500)}",
            _ => SecretRedactor.Redact(Cut(call.ToolInput?.ToJsonString(WorkFolder.Json) ?? "", ref complete))
        };
        return (head + body, complete);

        static string Cut(string value, ref bool complete)
        {
            if (value.Length <= ContentLimit) return value;
            complete = false;
            return value[..ContentLimit];
        }
    }

    public static GuardLogEntry Entry(GuardCall call, GuardVerdict verdict)
    {
        var command = SecretRedactor.Redact(GuardRules.Subject(call));
        return new GuardLogEntry
        {
            Time = DateTimeOffset.Now,
            Folder = call.ProjectDir ?? call.Cwd ?? string.Empty,
            Tool = call.ToolName,
            Command = command.Length > 500 ? command[..500] : command,
            Decision = verdict.Decision,
            Reason = verdict.Reason,
            Basis = verdict.Basis,
            RuleId = verdict.RuleId,
            Ms = verdict.Ms
        };
    }
}
