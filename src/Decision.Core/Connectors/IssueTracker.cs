using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Decision.Core.Connectors;

/// <summary>A GitHub or Jira request that did not work. The message never contains the token.</summary>
public sealed class TrackerException(string message) : Exception(message);

/// <summary>One change to make: a comment / labels / transition on an existing issue, or a new issue when Target is empty.</summary>
public sealed record TrackerChange(string Source, string Target, string Title, string Body, IReadOnlyList<string> Labels, string Transition);

/// <summary>JSON calls to one server with one token.</summary>
public sealed class TrackerClient
{
    private readonly HttpClient _http;
    private readonly Uri _root;
    private readonly AuthenticationHeaderValue? _auth;

    public TrackerClient(HttpClient http, string baseUrl, AuthenticationHeaderValue? auth)
    {
        if (!Uri.TryCreate(baseUrl.Trim().TrimEnd('/') + "/", UriKind.Absolute, out var root)
            || !(root.Scheme == Uri.UriSchemeHttps || (root.IsLoopback && root.Scheme == Uri.UriSchemeHttp)))
        {
            throw new TrackerException("baseUrl must start with https://.");
        }
        (_http, _root, _auth) = (http, root, auth);
    }

    public Uri Root => _root;

    internal static AuthenticationHeaderValue BearerAuth(string token)
    {
        var trimmed = token.Trim();
        if (trimmed.Length == 0 || trimmed.Any(c => c is <= ' ' or > '~'))
        {
            throw new TrackerException("The API token contains invalid characters (such as spaces, line breaks, or non-ASCII characters). Check Environment variables.");
        }
        try
        {
            return new AuthenticationHeaderValue("Bearer", trimmed);
        }
        catch (FormatException)
        {
            throw new TrackerException("The API token contains invalid characters (such as spaces, line breaks, or non-ASCII characters). Check Environment variables.");
        }
    }

    public async Task<JsonNode?> JsonAsync(HttpMethod method, string path, JsonNode? body, CancellationToken cancellationToken)
    {
        var text = await TextAsync(method, path, body, "application/json", cancellationToken);
        try
        {
            return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
        }
        catch (JsonException)
        {
            throw new TrackerException($"{_root.Host} did not answer with JSON. Check baseUrl.");
        }
    }

    public async Task<string> TextAsync(HttpMethod method, string path, JsonNode? body, string accept, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = new HttpRequestMessage(method, new Uri(_root, path));
            request.Headers.Authorization = _auth;
            request.Headers.Accept.ParseAdd(accept);
            request.Headers.UserAgent.ParseAdd("DecisionStudio");
            if (body is not null) request.Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
            HttpResponseMessage response;
            try
            {
                response = await _http.SendAsync(request, cancellationToken);
            }
            catch (HttpRequestException ex)
            {
                throw new TrackerException($"{_root.Host} could not be reached ({ex.HttpRequestError}).");
            }
            using (response)
            {
                var text = await response.Content.ReadAsStringAsync(cancellationToken);
                if (response.IsSuccessStatusCode) return text;
                // A rate limit is answered before anything is done, so a write can be repeated as well.
                var limited = response.StatusCode == HttpStatusCode.TooManyRequests
                    || (response.StatusCode == HttpStatusCode.Forbidden && response.Headers.RetryAfter is not null);
                if (limited && attempt == 0)
                {
                    var wait = response.Headers.RetryAfter?.Delta ?? TimeSpan.FromSeconds(5);
                    await Task.Delay(wait > TimeSpan.FromSeconds(30) ? TimeSpan.FromSeconds(30) : wait, cancellationToken);
                    continue;
                }
                var hint = response.StatusCode switch
                {
                    HttpStatusCode.Unauthorized => " Check the token.",
                    HttpStatusCode.Forbidden => " The token may not have the permission.",
                    HttpStatusCode.NotFound => " It does not exist, or the token cannot see it.",
                    >= HttpStatusCode.MultipleChoices and < HttpStatusCode.BadRequest => " The address has moved. Check baseUrl and the names.",
                    _ => string.Empty
                };
                throw new TrackerException($"{_root.Host} answered {(int)response.StatusCode}. {Detail(text)}{hint}".Trim());
            }
        }
    }

    /// <summary>GitHub: message. Jira: errorMessages and errors.</summary>
    private static string Detail(string text)
    {
        try
        {
            if (JsonNode.Parse(text) is JsonObject o)
            {
                var parts = new List<string?> { o["message"]?.ToString() };
                parts.AddRange((o["errorMessages"] as JsonArray ?? []).Select(x => x?.ToString()));
                parts.AddRange((o["errors"] as JsonObject ?? []).Select(p => $"{p.Key}: {p.Value}"));
                text = string.Join(" ", parts.Where(p => !string.IsNullOrWhiteSpace(p)));
            }
        }
        catch (JsonException)
        {
            text = string.Empty;
        }
        text = text.ReplaceLineEndings(" ");
        return text.Length > 300 ? text[..300] + "…" : text;
    }
}

public static partial class GitHubIssues
{
    private const int MaxDiffChars = 30_000;

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9-]*/[A-Za-z0-9._-]+$")]
    private static partial Regex RepositoryRegex();

    public static bool IsRepository(string value) => RepositoryRegex().IsMatch(value) && !value.EndsWith("/..", StringComparison.Ordinal) && !value.EndsWith("/.", StringComparison.Ordinal);

    public static TrackerClient Client(HttpClient http, string baseUrl, string? token) =>
        new(http, baseUrl, token is null ? null : TrackerClient.BearerAuth(token));

    /// <summary>Newest first. <paramref name="kind"/>: issues, pulls or both.</summary>
    public static async Task<List<Dictionary<string, object?>>> ReadAsync(TrackerClient client, string repository, string kind, string state, string labels,
        bool includeDiff, int max, List<string> notes, CancellationToken cancellationToken)
    {
        var records = new List<Dictionary<string, object?>>();
        var query = $"repos/{repository}/issues?state={Uri.EscapeDataString(state)}&per_page=100"
            + (labels.Trim().Length > 0 ? $"&labels={Uri.EscapeDataString(string.Join(",", ConnectorText.List(labels)))}" : string.Empty);
        for (var page = 1; page <= 20 && records.Count < max; page++)
        {
            var items = await client.JsonAsync(HttpMethod.Get, $"{query}&page={page}", null, cancellationToken) as JsonArray ?? [];
            foreach (var item in items.OfType<JsonObject>())
            {
                var isPull = item["pull_request"] is not null;
                if ((kind == "issues" && isPull) || (kind == "pulls" && !isPull)) continue;
                var record = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["source"] = $"#{item["number"]} {item["title"]}",
                    ["number"] = item["number"]?.GetValue<long>(),
                    ["title"] = item["title"]?.ToString(),
                    ["body"] = item["body"]?.ToString() ?? string.Empty,
                    ["state"] = item["state"]?.ToString(),
                    ["author"] = item["user"]?["login"]?.ToString(),
                    ["labels"] = Names(item["labels"], "name"),
                    ["assignees"] = Names(item["assignees"], "login"),
                    ["comments"] = item["comments"]?.GetValue<long>() ?? 0,
                    ["isPullRequest"] = isPull,
                    ["createdAt"] = item["created_at"]?.ToString(),
                    ["updatedAt"] = item["updated_at"]?.ToString(),
                    ["url"] = item["html_url"]?.ToString()
                };
                if (includeDiff && isPull) record["diff"] = await DiffAsync(client, repository, record["number"]!, notes, cancellationToken);
                records.Add(record);
                if (records.Count >= max) break;
            }
            if (items.Count < 100) break;
            if (page == 20) notes.Add("Stopped after the 2000 newest items.");
        }
        return records;
    }

    private static async Task<string> DiffAsync(TrackerClient client, string repository, object number, List<string> notes, CancellationToken cancellationToken)
    {
        try
        {
            var diff = await client.TextAsync(HttpMethod.Get, $"repos/{repository}/pulls/{number}", null, "application/vnd.github.diff", cancellationToken);
            if (diff.Length <= MaxDiffChars) return diff;
            notes.Add($"The diff of #{number} was cut at {MaxDiffChars} characters.");
            return diff[..MaxDiffChars] + "\n… (cut)";
        }
        catch (TrackerException ex)
        {
            notes.Add($"The diff of #{number} could not be read: {ex.Message}");
            return string.Empty;
        }
    }

    private static string Names(JsonNode? list, string field) =>
        string.Join(", ", (list as JsonArray ?? []).Select(x => (x is JsonObject o ? o[field] : x)?.ToString()).Where(x => !string.IsNullOrEmpty(x)));

    /// <summary>Returns the address of what was written.</summary>
    public static async Task<string> WriteAsync(TrackerClient client, string repository, TrackerChange change, CancellationToken cancellationToken)
    {
        var labels = new JsonArray([.. change.Labels.Select(l => (JsonNode)l)]);
        if (change.Target.Length == 0)
        {
            var created = await client.JsonAsync(HttpMethod.Post, $"repos/{repository}/issues",
                new JsonObject { ["title"] = change.Title, ["body"] = change.Body, ["labels"] = labels }, cancellationToken);
            return created?["html_url"]?.ToString() ?? change.Title;
        }
        var issue = $"repos/{repository}/issues/{change.Target}";
        if (change.Labels.Count > 0) await client.JsonAsync(HttpMethod.Post, issue + "/labels", new JsonObject { ["labels"] = labels }, cancellationToken);
        if (change.Body.Length == 0) return "#" + change.Target;
        var comment = await client.JsonAsync(HttpMethod.Post, issue + "/comments", new JsonObject { ["body"] = change.Body }, cancellationToken);
        return comment?["html_url"]?.ToString() ?? "#" + change.Target;
    }

    public static bool IsNumber(string value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0;
}

public static partial class JiraIssues
{
    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*-[0-9]+$")]
    private static partial Regex KeyRegex();

    public static bool IsKey(string value) => KeyRegex().IsMatch(value);

    /// <summary>With an email the token is a Jira Cloud API token, else a Data Center personal access token.</summary>
    public static TrackerClient Client(HttpClient http, string baseUrl, string email, string token) =>
        new(http, baseUrl, email.Trim().Length > 0
            ? new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{email.Trim()}:{token.Trim()}")))
            : TrackerClient.BearerAuth(token));

    public static async Task<List<Dictionary<string, object?>>> ReadAsync(TrackerClient client, bool cloud, string jql, string extraFields, int max,
        CancellationToken cancellationToken)
    {
        var extra = ConnectorText.List(extraFields);
        var fields = string.Join(",", new[] { "summary", "description", "status", "issuetype", "priority", "assignee", "reporter", "labels", "created", "updated" }.Concat(extra));
        var query = $"jql={Uri.EscapeDataString(jql)}&fields={Uri.EscapeDataString(fields)}";
        var records = new List<Dictionary<string, object?>>();
        string? next = null;
        while (records.Count < max)
        {
            var size = Math.Min(100, max - records.Count);
            // Version 2 on both, because it gives and takes plain text; version 3 uses a document tree.
            var page = await client.JsonAsync(HttpMethod.Get, cloud
                ? $"rest/api/2/search/jql?{query}&maxResults={size}" + (next is null ? string.Empty : $"&nextPageToken={Uri.EscapeDataString(next)}")
                : $"rest/api/2/search?{query}&maxResults={size}&startAt={records.Count}", null, cancellationToken);
            var issues = (page?["issues"] as JsonArray ?? []).OfType<JsonObject>().ToList();
            foreach (var issue in issues)
            {
                var f = issue["fields"] as JsonObject ?? [];
                var key = issue["key"]?.ToString();
                var record = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                {
                    ["source"] = $"{key} {f["summary"]}",
                    ["key"] = key,
                    ["summary"] = f["summary"]?.ToString(),
                    ["description"] = f["description"]?.ToString() ?? string.Empty,
                    ["status"] = Plain(f["status"]),
                    ["issueType"] = Plain(f["issuetype"]),
                    ["priority"] = Plain(f["priority"]),
                    ["assignee"] = Plain(f["assignee"]),
                    ["reporter"] = Plain(f["reporter"]),
                    ["labels"] = Plain(f["labels"]),
                    ["created"] = f["created"]?.ToString(),
                    ["updated"] = f["updated"]?.ToString(),
                    ["url"] = new Uri(client.Root, "browse/" + key).ToString()
                };
                foreach (var name in extra) record[name] = Plain(f[name]);
                records.Add(record);
            }
            next = page?["nextPageToken"]?.ToString();
            if (issues.Count == 0 || (cloud ? next is null : records.Count >= (page?["total"]?.GetValue<int>() ?? 0))) break;
        }
        return records;
    }

    private static object? Plain(JsonNode? node) => node switch
    {
        null => null,
        JsonArray a => string.Join(", ", a.Select(Plain).Where(x => x is not null)),
        JsonObject o => (o["displayName"] ?? o["name"] ?? o["value"])?.ToString() ?? o.ToJsonString(),
        JsonValue v when v.TryGetValue<decimal>(out var n) => n,
        _ => node.ToString()
    };

    public static async Task<string> WriteAsync(TrackerClient client, string project, string issueType, TrackerChange change, CancellationToken cancellationToken)
    {
        if (change.Target.Length == 0)
        {
            var fields = new JsonObject
            {
                ["project"] = new JsonObject { ["key"] = project },
                ["issuetype"] = new JsonObject { ["name"] = issueType },
                ["summary"] = change.Title,
                ["description"] = change.Body
            };
            if (change.Labels.Count > 0) fields["labels"] = new JsonArray([.. change.Labels.Select(l => (JsonNode)l)]);
            var created = await client.JsonAsync(HttpMethod.Post, "rest/api/2/issue", new JsonObject { ["fields"] = fields }, cancellationToken);
            return new Uri(client.Root, "browse/" + created?["key"]).ToString();
        }

        var issue = $"rest/api/2/issue/{change.Target}";
        string? transition = null;
        if (change.Transition.Length > 0)
        {
            // Looked up first, so a wrong name changes nothing.
            var list = (await client.JsonAsync(HttpMethod.Get, issue + "/transitions", null, cancellationToken))?["transitions"] as JsonArray ?? [];
            transition = list.FirstOrDefault(x => Same(x?["name"], change.Transition) || Same(x?["to"]?["name"], change.Transition))?["id"]?.ToString()
                ?? throw new TrackerException($"{change.Target} has no transition '{change.Transition}'. Available: {string.Join(", ", list.Select(x => x?["name"]))}.");
        }
        if (change.Labels.Count > 0)
        {
            await client.JsonAsync(HttpMethod.Put, issue, new JsonObject
            {
                ["update"] = new JsonObject { ["labels"] = new JsonArray([.. change.Labels.Select(l => (JsonNode)new JsonObject { ["add"] = l })]) }
            }, cancellationToken);
        }
        if (change.Body.Length > 0) await client.JsonAsync(HttpMethod.Post, issue + "/comment", new JsonObject { ["body"] = change.Body }, cancellationToken);
        if (transition is not null)
            await client.JsonAsync(HttpMethod.Post, issue + "/transitions", new JsonObject { ["transition"] = new JsonObject { ["id"] = transition } }, cancellationToken);
        return new Uri(client.Root, "browse/" + change.Target).ToString();
    }

    private static bool Same(JsonNode? node, string name) => string.Equals(node?.ToString(), name, StringComparison.OrdinalIgnoreCase);
}

public static class ConnectorText
{
    /// <summary>Comma-separated names without blanks and duplicates.</summary>
    public static List<string> List(string text) =>
        text.Split([',', '、', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
}
