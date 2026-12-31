using System.Text;
using System.Text.RegularExpressions;

namespace Decision.Core.Guard;

/// <summary>One simple command: its words without quotes.</summary>
internal sealed record SimpleCommand(List<string> Words, bool PowerShell);

/// <summary>
/// A command line cut into pipelines of simple commands, including the commands nested in it
/// (powershell -c, bash -c, $(...)). It is not a shell: anything it cannot follow sets Opaque,
/// and the caller then asks the person.
/// </summary>
internal sealed class CommandLine
{
    private const int MaxDepth = 4;

    public List<List<SimpleCommand>> Pipelines { get; } = [];
    /// <summary>The text of each level with quoted strings removed, for patterns that span commands.</summary>
    public List<string> Skeletons { get; } = [];
    public bool Opaque { get; private set; }

    public static CommandLine Parse(string command, bool powerShell)
    {
        var line = new CommandLine();
        line.Add(command, powerShell, 0);
        return line;
    }

    private static readonly string[] Wrappers =
        ["sudo", "doas", "env", "nohup", "time", "command", "builtin", "exec", "nice", "stdbuf", "setsid", "timeout", "start", "call", "then", "do", "else", "if", "while", "!"];

    public static string Name(string word)
    {
        var name = word.TrimStart('\\');
        var slash = name.LastIndexOfAny(['/', '\\']);
        if (slash >= 0) name = name[(slash + 1)..];
        name = name.ToLowerInvariant();
        foreach (var ext in new[] { ".exe", ".cmd", ".com", ".bat" })
        {
            if (name.EndsWith(ext, StringComparison.Ordinal)) return name[..^ext.Length];
        }

        return name;
    }

    private void Add(string text, bool powerShell, int depth)
    {
        if (depth > MaxDepth)
        {
            Opaque = true;
            return;
        }

        var nested = new List<string>();
        var pipeline = new List<SimpleCommand>();
        var words = new List<string>();
        var word = new StringBuilder();
        var skeleton = new StringBuilder();
        var inWord = false;

        void EndWord()
        {
            if (inWord) words.Add(word.ToString());
            word.Clear();
            inWord = false;
        }

        void EndCommand()
        {
            EndWord();
            if (words.Count > 0) pipeline.Add(new SimpleCommand(words, powerShell));
            words = [];
        }

        void EndPipeline()
        {
            EndCommand();
            if (pipeline.Count > 0) Pipelines.Add(pipeline);
            pipeline = [];
        }

        void Append(char c)
        {
            word.Append(c);
            inWord = true;
        }

        var escape = powerShell ? '`' : '\\';
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            var next = i + 1 < text.Length ? text[i + 1] : '\0';

            if (c == escape && next is '\r' or '\n')
            {
                i += next == '\r' && i + 2 < text.Length && text[i + 2] == '\n' ? 2 : 1;
                continue;
            }

            if (c == escape && next != '\0')
            {
                // In Git Bash an unquoted Windows path keeps its meaning to a reader; do not eat its separators.
                if (!powerShell && Regex.IsMatch(word.ToString(), "^[A-Za-z]:")) Append(c);
                else { Append(next); i++; }
                continue;
            }

            if (c == '\'')
            {
                var end = text.IndexOf('\'', i + 1);
                if (end < 0) { Opaque = true; end = text.Length; }
                word.Append(text, i + 1, end - i - 1);
                inWord = true;
                skeleton.Append("''");
                i = end;
                continue;
            }

            if (c == '"')
            {
                var start = i + 1;
                var quoted = new StringBuilder();
                var closed = false;
                var substitutes = false;
                for (i = start; i < text.Length; i++)
                {
                    var q = text[i];
                    if (q == '"') { closed = true; break; }
                    if (q == escape && i + 1 < text.Length && text[i + 1] is '"' or '$' or '`' or '\\') { quoted.Append(text[++i]); continue; }
                    if (q == '$' && i + 1 < text.Length && text[i + 1] == '(')
                    {
                        var close = Matching(text, i + 1, powerShell);
                        nested.Add(text[(i + 2)..close]);
                        substitutes = true;
                        quoted.Append(text, i, Math.Min(close + 1, text.Length) - i);
                        i = close;
                        continue;
                    }

                    if (q == '`' && !powerShell)
                    {
                        var close = MatchingBacktick(text, i);
                        if (close < 0)
                        {
                            Opaque = true;
                            quoted.Append(q);
                            continue;
                        }

                        nested.Add(text[(i + 1)..close]);
                        substitutes = true;
                        quoted.Append(text, i, close + 1 - i);
                        i = close;
                        continue;
                    }

                    quoted.Append(q);
                }

                if (!closed) Opaque = true;
                word.Append(quoted);
                inWord = true;
                skeleton.Append(substitutes ? "\"" + quoted + "\"" : "\"\"");
                continue;
            }

            skeleton.Append(c);

            if (c == '$' && next == '(')
            {
                var close = Matching(text, i + 1, powerShell);
                nested.Add(text[(i + 2)..close]);
                word.Append(text, i, Math.Min(close + 1, text.Length) - i);
                inWord = true;
                skeleton.Append(text, i + 1, Math.Min(close + 1, text.Length) - i - 1);
                i = close;
                continue;
            }

            if (c == '`' && !powerShell)
            {
                var close = MatchingBacktick(text, i);
                if (close < 0) { Opaque = true; continue; }
                nested.Add(text[(i + 1)..close]);
                word.Append(text, i, close + 1 - i);
                inWord = true;
                i = close;
                continue;
            }

            // ${name} and {} are part of a word; other braces and parentheses start or end a block.
            if (c == '{' && (next == '}' || (inWord && word[^1] == '$')))
            {
                var close = text.IndexOf('}', i + 1);
                if (close > i)
                {
                    word.Append(text, i, close + 1 - i);
                    inWord = true;
                    i = close;
                    continue;
                }
            }

            switch (c)
            {
                case ' ' or '\t' or '\r':
                    EndWord();
                    break;
                case '\n' or ';' or '(' or ')' or '{' or '}':
                    EndPipeline();
                    break;
                case '|' when next == '|':
                    EndPipeline();
                    i++;
                    break;
                case '|':
                    EndCommand();
                    if (next == '&') i++;
                    break;
                case '&' when next == '&':
                    EndPipeline();
                    i++;
                    break;
                case '&' when next == '>' || (i > 0 && text[i - 1] == '>'):
                    Append(c);
                    break;
                case '&':
                    EndPipeline();
                    break;
                case '#' when !inWord:
                    while (i + 1 < text.Length && text[i + 1] != '\n') i++;
                    break;
                case '>' or '<':
                    // Redirections become words of their own, so the file they name can be looked at.
                    if (inWord && word.ToString() is not ("1" or "2" or "&" or "*")) EndWord();
                    Append(c);
                    while (i + 1 < text.Length && text[i + 1] is '>' or '&') Append(text[++i]);
                    EndWord();
                    break;
                default:
                    Append(c);
                    break;
            }
        }

        EndPipeline();
        Skeletons.Add(skeleton.ToString());
        foreach (var inner in nested) Add(inner, powerShell, depth + 1);

        // Commands handed to another shell are read as commands too.
        foreach (var command in Pipelines.SelectMany(p => p).ToList().Where(c => c.PowerShell == powerShell))
        {
            if (Expanded.Add(command)) Expand(command, depth);
        }
    }

    private HashSet<SimpleCommand> Expanded { get; } = new(ReferenceEqualityComparer.Instance);

    /// <summary>The words from the command name on, without sudo, env assignments and the like.</summary>
    public static List<string> Unwrap(List<string> words)
    {
        var i = 0;
        while (i < words.Count - 1)
        {
            var name = Name(words[i]);
            if (Wrappers.Contains(name) || words[i] == "." || Regex.IsMatch(words[i], @"^[A-Za-z_]\w*=", RegexOptions.None, TimeSpan.FromSeconds(1)))
            {
                i++;
                while (i < words.Count - 1 && (words[i].StartsWith('-') || Regex.IsMatch(words[i], @"^\d+[smhd]?$"))) i++;
                continue;
            }

            break;
        }

        return words.GetRange(i, words.Count - i);
    }

    private void Expand(SimpleCommand command, int depth)
    {
        var words = Unwrap(command.Words);
        var name = Name(words[0]);
        var args = words.Skip(1).ToList();
        switch (name)
        {
            case "bash" or "sh" or "zsh" or "dash" or "ash" or "ksh":
                var c = args.FindIndex(a => Regex.IsMatch(a, "^-[a-z]*c[a-z]*$"));
                if (c >= 0 && c + 1 < args.Count) Add(args[c + 1], false, depth + 1);
                break;
            case "powershell" or "pwsh":
                ExpandPowerShell(args, depth);
                break;
            case "cmd":
                var k = args.FindIndex(a => a.ToLowerInvariant() is "/c" or "/k" or "//c");
                if (k >= 0) Add(string.Join(' ', args.Skip(k + 1)), true, depth + 1);
                break;
            case "eval" or "iex" or "invoke-expression":
                var text = string.Join(' ', args.Where(a => !a.Equals("-Command", StringComparison.OrdinalIgnoreCase)));
                if (text.StartsWith('$')) Opaque = true;
                else if (text.Length > 0) Add(text, command.PowerShell, depth + 1);
                break;
            case "wsl":
                if (args.Count > 0) Add(string.Join(' ', args.SkipWhile(a => a.StartsWith('-'))), false, depth + 1);
                break;
            case "ssh":
                if (args.Count > 1 && args[^1].Contains(' ')) Add(args[^1], false, depth + 1);
                break;
            case "su":
                var s = args.IndexOf("-c");
                if (s >= 0 && s + 1 < args.Count) Add(args[s + 1], false, depth + 1);
                break;
            case "start-process" or "saps":
                var shell = args.FindIndex(a => Name(a) is "powershell" or "pwsh" or "cmd" or "bash");
                if (shell >= 0)
                {
                    Add(string.Join(' ', args.Skip(shell).Where(a => !a.Equals("-ArgumentList", StringComparison.OrdinalIgnoreCase)
                        && !a.Equals("-FilePath", StringComparison.OrdinalIgnoreCase))), true, depth + 1);
                }

                break;
            case "osascript":
                ExpandOsascript(args, depth);
                break;
        }
    }

    private void ExpandOsascript(List<string> args, int depth)
    {
        var scripts = new List<string>();
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] == "-e" && i + 1 < args.Count)
            {
                scripts.Add(args[++i]);
            }
            else if (args[i] is "-l" or "-s" && i + 1 < args.Count)
            {
                i++;
            }
            else if (args[i] == "-")
            {
                Opaque = true;
            }
        }

        foreach (var script in scripts)
        {
            var matches = Regex.Matches(script, @"\bdo\s+shell\s+script\b\s*", RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));
            foreach (Match m in matches)
            {
                var start = m.Index + m.Length;
                if (start < script.Length && script[start] == '"')
                {
                    var inner = new StringBuilder();
                    var closed = false;
                    for (var j = start + 1; j < script.Length; j++)
                    {
                        var ch = script[j];
                        if (ch == '\\' && j + 1 < script.Length)
                        {
                            inner.Append(script[++j]);
                            continue;
                        }
                        if (ch == '"')
                        {
                            closed = true;
                            break;
                        }
                        inner.Append(ch);
                    }
                    if (closed) Add(inner.ToString(), false, depth + 1);
                    else Opaque = true;
                }
                else
                {
                    Opaque = true;
                }
            }
        }
    }

    private void ExpandPowerShell(List<string> args, int depth)
    {
        for (var i = 0; i < args.Count; i++)
        {
            var flag = args[i].ToLowerInvariant();
            if (flag.Length > 1 && flag[0] is '-' or '/')
            {
                var option = flag[1..];
                if (option == "ec" || "encodedcommand".StartsWith(option, StringComparison.Ordinal))
                {
                    try
                    {
                        Add(Encoding.Unicode.GetString(Convert.FromBase64String(i + 1 < args.Count ? args[i + 1] : "?")), true, depth + 1);
                    }
                    catch (FormatException)
                    {
                        Opaque = true;
                    }

                    return;
                }

                if ("command".StartsWith(option, StringComparison.Ordinal))
                {
                    var rest = string.Join(' ', args.Skip(i + 1));
                    if (rest == "-") Opaque = true;
                    else Add(rest, true, depth + 1);
                    return;
                }

                if ("file".StartsWith(option, StringComparison.Ordinal)) return;
                if ("executionpolicy".StartsWith(option, StringComparison.Ordinal) || option is "ep" or "version" or "windowstyle" or "w") i++;
                continue;
            }

            Add(string.Join(' ', args.Skip(i)), true, depth + 1);
            return;
        }
    }

    /// <summary>Index of the unescaped backtick that closes the one at open, or -1.</summary>
    private static int MatchingBacktick(string text, int open)
    {
        for (var i = open + 1; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                i++;
                continue;
            }

            if (text[i] == '`') return i;
        }

        return -1;
    }

    /// <summary>Index of the parenthesis that closes the one at open, or the end of the text.</summary>
    private int Matching(string text, int open, bool powerShell)
    {
        var escape = powerShell ? '`' : '\\';
        var level = 0;
        var quote = '\0';
        for (var i = open; i < text.Length; i++)
        {
            var c = text[i];
            if (quote == '"')
            {
                if (c == escape && i + 1 < text.Length)
                {
                    i++;
                    continue;
                }

                if (c == '$' && i + 1 < text.Length && text[i + 1] == '(')
                {
                    i = Matching(text, i + 1, powerShell);
                    continue;
                }

                if (c == '"') quote = '\0';
            }
            else if (quote == '\'')
            {
                if (powerShell && c == '\'' && i + 1 < text.Length && text[i + 1] == '\'')
                {
                    i++;
                    continue;
                }

                if (c == '\'') quote = '\0';
            }
            else
            {
                if (c == escape && i + 1 < text.Length)
                {
                    i++;
                    continue;
                }

                if (c == '#' && (i == open + 1 || text[i - 1] is ' ' or '\t' or '\n' or ';' or '('))
                {
                    while (i + 1 < text.Length && text[i + 1] != '\n') i++;
                    continue;
                }

                if (c is '\'' or '"') quote = c;
                else if (c == '(') level++;
                else if (c == ')' && --level == 0) return i;
            }
        }

        Opaque = true;
        return text.Length;
    }
}
