using System.Diagnostics.CodeAnalysis;

namespace Decision.Desktop;

/// <summary>
/// Validates external URIs before launching them via the OS shell. Only http and https URLs are permitted so
/// WebView2 navigation or new-window requests cannot invoke file:, UNC, or custom protocol handlers (e.g. ms-msdt:).
/// </summary>
internal static class ExternalUri
{
    public static bool TryParseAllowed(string? rawUri, [NotNullWhen(true)] out Uri? allowed)
    {
        allowed = null;
        if (string.IsNullOrWhiteSpace(rawUri))
        {
            return false;
        }

        var trimmed = rawUri.Trim();
        foreach (var ch in trimmed)
        {
            if (char.IsControl(ch))
            {
                return false;
            }
        }

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var parsed)
            || !parsed.IsAbsoluteUri
            || parsed.IsFile
            || parsed.IsUnc)
        {
            return false;
        }

        if (!string.Equals(parsed.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase)
            && !string.Equals(parsed.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(parsed.Host))
        {
            return false;
        }

        allowed = parsed;
        return true;
    }
}
