using System.Text.RegularExpressions;

namespace Decision.Core.Guard;

/// <summary>Hides passwords, keys and tokens before a command is sent to a model or written to the log.</summary>
public static class SecretRedactor
{
    private const string Mask = "***";
    private const string SecretName = @"(?:key|token|secret|passw(?:or)?d|passwd|pwd|credential)";

    // A value is a quoted string or a run without spaces and separators.
    private const string Value = """(?:"[^"\r\n]*"|'[^'\r\n]*'|[^\s"';&|<>]+)""";

    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(1);

    private static readonly (Regex Pattern, string With)[] Rules =
    [
        Rule(@"-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z ]*PRIVATE KEY-----|\z)", Mask),
        Rule(@"(?<=\b(?:Authorization|Proxy-Authorization)\s*[:=]\s*[""']?(?:(?:Bearer|Basic|Token|ApiKey)\s+)?)(?!(?:Bearer|Basic|Token|ApiKey)\b)[^\s""']+", Mask),
        Rule(@"(?<=\bBearer\s+)[A-Za-z0-9._~+/=-]{8,}", Mask),
        Rule(@"(?<=\b(?:X-Api-Key|Api-Key|X-Auth-Token|Cookie|Set-Cookie)\s*:\s*)[^""'\r\n]+", Mask),
        // --password x, --api-key=x, -Token x
        Rule(@"(?<=(?<![\w-])--?[\w-]*" + SecretName + @"[\w-]*(?:\s+|=|:))(?![-$])" + Value, Mask),
        // NAME=value, $env:API_KEY = "x", "password": "x"
        Rule(@"(?<=[\w.]*" + SecretName + @"[\w.]*[""']?\s*[=:]\s*)(?![$\s*])" + Value, Mask),
        Rule(@"(?<=\b(?:sshpass)\s+-p\s*)" + Value, Mask),
        Rule(@"(?<=\b(?:mysql|mysqldump|mariadb)\b[^\r\n|;&]*\s-p)(?![\s-])" + Value, Mask),
        Rule(@"(?<=\b(?:curl|wget)\b[^\r\n|;&]*\s(?:-u|--user|--proxy-user)(?:\s*|=\s*)[""']?[^\s:""']+:)[^\s""']+", Mask),
        Rule(@"(?<=\bConvertTo-SecureString(?:\s+-(?:AsPlainText|Force))*(?:\s+-String(?:\s+|:)|\s+))(?![-$])" + Value, Mask),
        Rule(@"(?<=\b[a-z][a-z0-9+.-]*://)[^/\s:@""']*:[^/\s@""']+(?=@)", Mask),
        Rule(@"\b(?:sk-[A-Za-z0-9_-]{8,}|gh[pousr]_[A-Za-z0-9]{16,}|github_pat_[A-Za-z0-9_]{20,}|AKIA[0-9A-Z]{16}|ASIA[0-9A-Z]{16}|xox[abposr]-[A-Za-z0-9-]{8,}|AIza[0-9A-Za-z_-]{20,}|glpat-[A-Za-z0-9_-]{16,})", Mask),
        Rule(@"\beyJ[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}\.[A-Za-z0-9_-]{8,}", Mask)
    ];

    private static (Regex, string) Rule(string pattern, string with) =>
        (new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled, Limit), with);

    public static string Redact(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        try
        {
            foreach (var (pattern, with) in Rules) text = pattern.Replace(text, with);
            return text;
        }
        catch (RegexMatchTimeoutException)
        {
            // Better to show nothing than something that was not checked.
            return Mask;
        }
    }
}
