using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Decision.Core.Connectors;

/// <summary>Posts messages to a Teams Workflows webhook or a Slack incoming webhook. Errors never contain the URL.</summary>
public static class ChatWebhook
{
    private const int MaxChars = 20_000;

    public static JsonObject BuildPayload(string connectorId, string title, string body)
    {
        title = Clip(title.Trim(), 200);
        body = Clip(body.Trim(), MaxChars);
        if (string.Equals(connectorId, "slack", StringComparison.OrdinalIgnoreCase))
        {
            // Escaped so that text from a record cannot mention the channel (<!channel>) or disguise a link (<url|text>).
            static string Safe(string s) => s.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");
            var head = title.Length > 0 ? $"*{Safe(title.ReplaceLineEndings(" "))}*\n" : string.Empty;
            return new JsonObject { ["text"] = head + Safe(body) };
        }

        var blocks = new JsonArray();
        if (title.Length > 0)
        {
            blocks.Add(new JsonObject { ["type"] = "TextBlock", ["text"] = title, ["weight"] = "Bolder", ["size"] = "Medium", ["wrap"] = true });
        }
        foreach (var line in body.ReplaceLineEndings("\n").Split('\n').Where(l => !string.IsNullOrWhiteSpace(l)))
        {
            blocks.Add(new JsonObject { ["type"] = "TextBlock", ["text"] = line, ["wrap"] = true, ["spacing"] = "Small" });
        }
        return new JsonObject
        {
            ["type"] = "message",
            ["attachments"] = new JsonArray(new JsonObject
            {
                ["contentType"] = "application/vnd.microsoft.card.adaptive",
                ["contentUrl"] = null,
                ["content"] = new JsonObject
                {
                    ["$schema"] = "http://adaptivecards.io/schemas/adaptive-card.json",
                    ["type"] = "AdaptiveCard",
                    ["version"] = "1.4",
                    ["body"] = blocks
                }
            })
        };
    }

    /// <summary>Why the URL cannot be used, or null.</summary>
    public static string? CheckUrl(string connectorId, string url)
    {
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var uri)) return "The webhook URL is not a valid URL.";
        if (uri.IsLoopback && (uri.Scheme is "http" or "https")) return null;
        if (uri.Scheme != Uri.UriSchemeHttps) return "The webhook URL must start with https://.";
        if (string.Equals(connectorId, "slack", StringComparison.OrdinalIgnoreCase)
            && !uri.Host.Equals("hooks.slack.com", StringComparison.OrdinalIgnoreCase)
            && !uri.Host.Equals("hooks.slack-gov.com", StringComparison.OrdinalIgnoreCase))
        {
            return "The webhook URL is not a Slack incoming webhook (hooks.slack.com).";
        }
        return null;
    }

    /// <summary>Sends one message. Returns null on success, else the reason.</summary>
    public static async Task<string?> SendAsync(HttpClient http, string url, JsonObject payload, TimeSpan timeout, CancellationToken cancellationToken)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        limit.CancelAfter(timeout);
        try
        {
            for (var attempt = 0; ; attempt++)
            {
                using var content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json");
                using var response = await http.PostAsync(url.Trim(), content, limit.Token);
                if (response.StatusCode == HttpStatusCode.TooManyRequests && attempt == 0)
                {
                    var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(2);
                    await Task.Delay(wait > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : wait, limit.Token);
                    continue;
                }
                if (response.IsSuccessStatusCode) return null;
                var detail = (await response.Content.ReadAsStringAsync(limit.Token)).ReplaceLineEndings(" ").Trim();
                return $"The webhook answered {(int)response.StatusCode}. {Clip(detail, 200)}".Trim();
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return $"The webhook did not answer within {timeout.TotalSeconds:0} seconds. The message may have been delivered.";
        }
        catch (HttpRequestException ex)
        {
            return $"The webhook could not be reached ({ex.HttpRequestError}).";
        }
    }

    private static string Clip(string s, int max)
    {
        if (s.Length <= max) return s;
        return s[..(char.IsHighSurrogate(s[max - 1]) ? max - 1 : max)] + "…";
    }
}
