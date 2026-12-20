using System.Globalization;

namespace Decision.Core.Engine;

/// <summary>
/// One quoted CSV cell. Text that Excel would run as a formula (starting with =, +, -, @, tab or CR, e.g.
/// "=HYPERLINK(...)" copied from an input document or an LLM reply) gets a leading apostrophe so it opens as text.
/// Plain numbers such as "-5" or "+3.2" cannot run anything and are left as they are.
/// </summary>
public static class CsvCell
{
    public static string Escape(object? value)
    {
        var text = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        if (NeedsFormulaGuard(text))
        {
            text = "'" + text;
        }

        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }

    public static bool NeedsFormulaGuard(string text) =>
        text.Length > 0
        && text[0] is '=' or '+' or '-' or '@' or '\t' or '\r'
        && !IsPlainNumber(text);

    private static bool IsPlainNumber(string text) =>
        double.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent,
            CultureInfo.InvariantCulture, out _);
}
