using System.Text.RegularExpressions;

namespace Decision.Core.Work;

/// <summary>
/// A guess, from its name and first values, that a column holds personal data. Every screen that sends a list to an AI
/// uses this one, and leaves such a column out until the user ticks it.
/// </summary>
public static partial class PersonalData
{
    [GeneratedRegex(@"氏名|名前|姓名|フルネーム|^[姓名]$|お?(客|客様|顧客|得意先|依頼者|申請者|申込者|会員|利用者|患者|社員|担当者|記入者)様?名|担当者|依頼者|申請者|メール|電話|携帯|^tel$|phone|住所|address|郵便|zip|postal|生年月日|誕生日|birth|マイナンバー|社員番号|口座|カード番号|card ?number|password|パスワード|e-?mail|^name$|(full|first|last|customer|user|contact|employee|patient)[ _]?name", RegexOptions.IgnoreCase)]
    private static partial Regex Name();

    [GeneratedRegex("本文|内容|body|content|message|^text$", RegexOptions.IgnoreCase)]
    private static partial Regex BodyName();

    [GeneratedRegex(@"^\s*([\w.+-]+@[\w-]+(\.[\w-]+)+|(\+81[- ]?|0)\d{1,4}[- ]?\d{1,4}[- ]?\d{3,4}|〒?\s*\d{3}-\d{4})\s*$")]
    private static partial Regex Value();

    public static bool Looks(string column, IEnumerable<string> values)
    {
        var first = values.Where(v => v.Trim().Length > 0).Take(50).ToList();
        // A long body stays in even when it quotes an address or a mail: without it there is nothing to ask about.
        if (BodyName().IsMatch(column) || (first.Count > 0 && first.Average(v => v.Length) > 60)) return false;
        return Name().IsMatch(column.Trim()) || (first.Count > 0 && first.Count(v => Value().IsMatch(v)) * 2 >= first.Count);
    }
}
