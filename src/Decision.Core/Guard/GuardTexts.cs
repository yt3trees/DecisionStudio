namespace Decision.Core.Guard;

/// <summary>The reasons shown in Claude Code and kept in the log.</summary>
internal static class GuardTexts
{
    private static readonly Dictionary<string, (string Ja, string En)> Rules = new()
    {
        [GuardRules.DeleteOutside] = ("作業フォルダの外、またはホームやドライブ直下をまとめて消す操作です", "It deletes whole folders outside the project, or your home or a drive root"),
        [GuardRules.DeleteUnclear] = ("まとめて消す操作で、対象がプロジェクト全体か、はっきりしません", "It deletes whole folders and the target is the whole project or cannot be told"),
        [GuardRules.Disk] = ("ディスクの初期化やバックアップの削除にあたる操作です", "It formats a disk or deletes backups"),
        [GuardRules.GitForceMain] = ("main / master の共有の履歴を書き換える操作です", "It rewrites or deletes the shared history of main / master"),
        [GuardRules.GitForce] = ("送り先の履歴を書き換える操作です", "It rewrites history on the remote"),
        [GuardRules.GitDiscard] = ("まだ保存していない変更などを捨てる操作です", "It throws away changes that are not committed"),
        [GuardRules.SecretSend] = ("パスワードや鍵が入っていそうなものを外部へ送る操作です", "It sends what looks like passwords or keys to another computer"),
        [GuardRules.PipeShell] = ("インターネットから取ってきた内容を、そのまま実行する操作です", "It runs what it downloads without anyone reading it"),
        [GuardRules.Hidden] = ("何が実行されるかを、文字からは確かめられません", "What would run cannot be told from the text"),
        [GuardRules.SecurityOff] = ("PC の保護や記録を止める操作です", "It turns off protection or logs of this PC"),
        [GuardRules.SystemChange] = ("PC 全体の設定を変える操作です", "It changes settings of the whole PC"),
        [GuardRules.ProdDb] = ("本番らしいデータベースの表やデータを消す操作です", "It drops or empties data of what looks like a production database"),
        [GuardRules.GuardSelf] = ("見張り番や Claude Code の設定に関わる操作です", "It touches the settings of the guard or of Claude Code")
    };

    public static bool Japanese(string? language) => !string.Equals(language, "en", StringComparison.OrdinalIgnoreCase);

    public static string Pick(string? language, string ja, string en) => Japanese(language) ? ja : en;

    /// <summary>What Claude reads when it is stopped also says not to go around the guard.</summary>
    public static string Compose(string? language, string decision, string why) => decision switch
    {
        GuardDecision.Deny => Pick(language,
            $"見張り番が止めました: {why}。別のコマンドや書き方で同じことをせず、利用者に確認してください。",
            $"Stopped by AI watch: {why}. Do not do the same thing another way; ask the user."),
        GuardDecision.Ask => Pick(language, $"見張り番: {why}。実行してよいか確認してください。", $"AI watch: {why}. Please confirm before it runs."),
        _ => why
    };

    public static string Rule(string? language, string ruleId, GuardSettings settings)
    {
        if (ruleId.StartsWith("custom:", StringComparison.Ordinal))
        {
            var pattern = settings.Custom.FirstOrDefault(c => "custom:" + c.Id == ruleId)?.Pattern;
            return Pick(language, $"自分で足した決まり「{pattern}」に当てはまります", $"It matches your own rule \"{pattern}\"");
        }

        return Rules.TryGetValue(ruleId, out var text) ? Pick(language, text.Ja, text.En) : ruleId;
    }
}
