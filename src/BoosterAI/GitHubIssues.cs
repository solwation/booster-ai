using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>One issue of a repository, as text from GitHub: shown as plain text and never treated as instructions (#767).</summary>
internal sealed record RepositoryIssue(int Number, string Title, IReadOnlyList<string> Labels, IReadOnlyList<string> Assignees,
    DateTimeOffset UpdatedAt, int Comments, bool Closed = false, int TasksDone = 0, int Tasks = 0)
{
    /// <summary>Someone works on it, or it waits for integration: the labels that put an issue in Issueflow's In progress column.</summary>
    internal bool InProgress => !Closed && Labels.Any(IsWorkLabel);
    /// <summary>Finished work that waits to be integrated.</summary>
    internal bool AwaitsIntegration => !Closed && Labels.Any(l => Normalize(l) == "integration ready");
    /// <summary>An orchestra's coordination thread, not work; Issueflow can hide it too.</summary>
    internal bool IsCoordination => Labels.Any(l => Normalize(l) is "orkester" or "agent coordination");

    // As Issueflow's built-in rules (src/lib/model.ts); a board's own custom work label is not known here.
    private static bool IsWorkLabel(string label) => Normalize(label)
        is "in progress" or "status in progress" or "wip" or "working" or "doing" or "pågår" or "integration ready";

    private static string Normalize(string label) => Regex.Replace(label.ToLowerInvariant().Trim(), @"[\s_:-]+", " ");
}

internal sealed record IssueComment(string Author, string Text, DateTimeOffset At);

/// <summary>A repository's open issues, latest change first. <paramref name="More"/>: it has more than were read.</summary>
internal sealed record RepositoryIssues(string Repository, IReadOnlyList<RepositoryIssue> Open, bool More);

/// <summary>Why an answer is missing or old.</summary>
internal enum IssuesProblem { None, NoToken, NoAccess, Quota, Offline }

/// <summary>
/// Reads issues and comments from GitHub with the token validated for Issueflow (#767). Read only, only from api.github.com, and only
/// while there is a token. Answers are kept in memory and asked for again with their ETag, which costs no quota when nothing changed;
/// after a failure the last answer stays and the next request waits. One request at a time.
/// </summary>
internal sealed class GitHubIssues(HttpClient http, Func<string?> token, Func<DateTimeOffset>? clock = null)
{
    internal const int PageSize = 100, ShownComments = 10, MaxText = 4000, MaxCached = 200;
    internal static readonly TimeSpan Fresh = TimeSpan.FromMinutes(2);

    internal static HttpClient CreateHttp() => new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
    {
        Timeout = TimeSpan.FromSeconds(12), MaxResponseContentBufferSize = 16 * 1024 * 1024
    };

    private sealed class Entry
    {
        internal object? Value;
        internal string? ETag;
        internal DateTimeOffset At, RetryAt;
        internal IssuesProblem Problem;
    }

    private readonly Func<DateTimeOffset> _clock = clock ?? (() => DateTimeOffset.UtcNow);
    private readonly SemaphoreSlim _gate = new(1);
    private readonly Dictionary<string, Entry> _cache = new(StringComparer.OrdinalIgnoreCase);
    private string? _token;
    private DateTimeOffset _quotaUntil;

    internal bool HasToken => !string.IsNullOrEmpty(token());

    /// <summary>The token was changed or removed: nothing read with it stays.</summary>
    internal async Task ClearAsync()
    {
        await _gate.WaitAsync();
        try { Forget(null); }
        finally { _gate.Release(); }
    }

    private void Forget(string? next)
    {
        _cache.Clear();
        _token = next;
        _quotaUntil = default;
    }

    /// <summary>The open issues of <paramref name="repository"/> ("owner/name"); the last known ones with a problem when GitHub does not answer.</summary>
    internal async Task<(RepositoryIssues? Issues, IssuesProblem Problem)> OpenAsync(string repository, CancellationToken cancel = default)
    {
        var path = $"repos/{repository}/issues?state=open&sort=updated&direction=desc&per_page={PageSize}";
        var (page, problem) = await GetAsync(path, Fresh, Page, cancel);
        if (page is null) return (null, problem);
        var issues = page.Issues;
        if (page.Full)
        {
            // What is being worked on may not have changed lately: ask for it by the label the orchestra sets.
            var (labelled, _) = await GetAsync(path + "&labels=in-progress", Fresh, Page, cancel);
            if (labelled is not null) issues = [.. issues, .. labelled.Issues.Where(i => issues.All(known => known.Number != i.Number))];
        }
        return (new(repository, issues, page.Full), problem);
    }

    /// <summary>One issue, open or closed; for a number the agent reported that is not among the open ones.</summary>
    internal async Task<(RepositoryIssue? Issue, IssuesProblem Problem)> IssueAsync(string repository, int number, CancellationToken cancel = default)
    {
        var (found, problem) = await GetAsync($"repos/{repository}/issues/{number.ToString(CultureInfo.InvariantCulture)}", Fresh,
            e => new Holder(Issue(e)), cancel);
        return (found?.Issue, problem);
    }

    /// <summary>The latest comments of <paramref name="issue"/>, oldest first, at most <see cref="ShownComments"/>.</summary>
    internal async Task<(IReadOnlyList<IssueComment>? Comments, IssuesProblem Problem)> CommentsAsync(string repository, RepositoryIssue issue,
        CancellationToken cancel = default)
    {
        if (issue.Comments == 0) return ([], IssuesProblem.None);
        var (size, page) = LastPage(issue.Comments);
        var path = string.Create(CultureInfo.InvariantCulture, $"repos/{repository}/issues/{issue.Number}/comments?per_page={size}&page={page}");
        // A comment changes the issue's own time, so an unchanged issue needs no new request.
        return await GetAsync(path + "#" + issue.UpdatedAt.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture), TimeSpan.MaxValue,
            Comments, cancel);
    }

    /// <summary>The page size that puts the latest comments on one page: GitHub lists an issue's comments oldest first only.</summary>
    internal static (int Size, int Page) LastPage(int count)
    {
        for (var size = ShownComments; size <= PageSize; size++)
            if (count - (count - 1) / size * size is var last && last >= Math.Min(ShownComments, count)) return (size, (count - 1) / size + 1);
        return (PageSize, (count - 1) / PageSize + 1);
    }

    private sealed record IssuePage(IReadOnlyList<RepositoryIssue> Issues, bool Full);
    private sealed record Holder(RepositoryIssue? Issue);

    private async Task<(T? Value, IssuesProblem Problem)> GetAsync<T>(string key, TimeSpan fresh, Func<JsonElement, T> parse, CancellationToken cancel)
        where T : class
    {
        await _gate.WaitAsync(cancel);
        try
        {
            var current = token();
            if (string.IsNullOrEmpty(current)) { Forget(null); return (null, IssuesProblem.NoToken); }
            if (current != _token) Forget(current);
            var now = _clock();
            if (!_cache.TryGetValue(key, out var entry))
            {
                if (_cache.Count >= MaxCached) _cache.Remove(_cache.MinBy(e => e.Value.At).Key);
                _cache[key] = entry = new Entry();
            }
            var value = entry.Value as T;
            if (entry.Problem == IssuesProblem.None && value is not null && now - entry.At < fresh) return (value, IssuesProblem.None);
            if (now < _quotaUntil) return (value, IssuesProblem.Quota);
            if (now < entry.RetryAt) return (value, entry.Problem);

            using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.github.com/" + key.Split('#')[0]);
            request.Headers.UserAgent.ParseAdd("BoosterAI");
            request.Headers.Accept.ParseAdd("application/vnd.github+json");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", current);
            if (value is not null && entry.ETag is { } known) request.Headers.TryAddWithoutValidation("If-None-Match", known);
            try
            {
                using var response = await http.SendAsync(request, cancel);
                // The account changed while GitHub answered: this answer belongs to the old one.
                if (token() != current) { Forget(null); return (null, IssuesProblem.NoToken); }
                if (response.StatusCode == HttpStatusCode.NotModified && value is not null)
                {
                    (entry.At, entry.Problem) = (now, IssuesProblem.None);
                    return (value, IssuesProblem.None);
                }
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    using var json = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancel));
                    value = parse(json.RootElement);
                    (entry.Value, entry.ETag, entry.At, entry.Problem) = (value, response.Headers.ETag?.ToString(), now, IssuesProblem.None);
                    return (value, IssuesProblem.None);
                }
                if (QuotaReset(response, now) is { } until)
                {
                    _quotaUntil = until;
                    return (value, IssuesProblem.Quota);
                }
                if ((int)response.StatusCode >= 500) return Failed(IssuesProblem.Offline, TimeSpan.FromMinutes(1));
                // No permission, no such repository or a renamed one: what was read before is no longer ours to show.
                entry.Value = value = null;
                return Failed(IssuesProblem.NoAccess, TimeSpan.FromMinutes(10));
            }
            catch (Exception e) when (e is HttpRequestException or JsonException or InvalidOperationException or IOException
                || e is OperationCanceledException && !cancel.IsCancellationRequested)
            {
                return Failed(IssuesProblem.Offline, TimeSpan.FromMinutes(1));
            }

            (T?, IssuesProblem) Failed(IssuesProblem problem, TimeSpan wait)
            {
                (entry.Problem, entry.RetryAt) = (problem, now + wait);
                return (value, problem);
            }
        }
        finally { _gate.Release(); }
    }

    // https://docs.github.com/rest/using-the-rest-api/rate-limits-for-the-rest-api: wait for retry-after, else for the reset time.
    private static DateTimeOffset? QuotaReset(HttpResponseMessage response, DateTimeOffset now)
    {
        if (response.StatusCode is not (HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)) return null;
        string? Header(string name) => response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;
        DateTimeOffset until;
        if (response.Headers.RetryAfter?.Delta is { } delta) until = now + delta;
        else if (Header("x-ratelimit-remaining") == "0" && long.TryParse(Header("x-ratelimit-reset"), NumberStyles.None, CultureInfo.InvariantCulture, out var reset)
            && reset < 253402300800) until = DateTimeOffset.FromUnixTimeSeconds(reset);
        else if (response.StatusCode == HttpStatusCode.TooManyRequests) until = now.AddMinutes(1);
        else return null;
        var (least, most) = (now.AddMinutes(1), now.AddHours(1));
        return until < least ? least : until > most ? most : until;
    }

    private static IssuePage Page(JsonElement root)
    {
        var items = root.EnumerateArray().ToList();
        return new(items.Select(Issue).OfType<RepositoryIssue>().ToList(), items.Count >= PageSize);
    }

    private static RepositoryIssue? Issue(JsonElement e)
    {
        // The issues endpoint lists pull requests too.
        if (e.TryGetProperty("pull_request", out _)) return null;
        // The task list in the description (#790): only how many points it has and how many are ticked are kept.
        var tasks = Regex.Matches(Text(e, "body"), @"^[ \t>]*(?:[-*+]|[0-9]{1,3}[.)])[ \t]+\[([ xX])\][ \t]", RegexOptions.Multiline | RegexOptions.CultureInvariant);
        return new(e.GetProperty("number").GetInt32(), OneLine(Text(e, "title"), 300), Names(e, "labels", "name"), Names(e, "assignees", "login"),
            Time(e, "updated_at"), e.TryGetProperty("comments", out var c) && c.TryGetInt32(out var count) ? Math.Max(0, count) : 0,
            Text(e, "state") == "closed", tasks.Count(t => t.Groups[1].Value != " "), tasks.Count);
    }

    private static IReadOnlyList<IssueComment> Comments(JsonElement root) => root.EnumerateArray().Select(e => new IssueComment(
            e.TryGetProperty("user", out var user) && user.ValueKind == JsonValueKind.Object ? OneLine(Text(user, "login"), 100) : "ghost",
            Lines(Text(e, "body")), Time(e, "created_at")))
        .TakeLast(ShownComments).ToList();

    private static IReadOnlyList<string> Names(JsonElement e, string list, string name) =>
        e.TryGetProperty(list, out var items) && items.ValueKind == JsonValueKind.Array
            ? items.EnumerateArray().Where(i => i.ValueKind == JsonValueKind.Object).Select(i => OneLine(Text(i, name), 100)).Where(n => n.Length > 0).ToList() : [];

    private static string Text(JsonElement e, string name) =>
        e.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    private static DateTimeOffset Time(JsonElement e, string name) =>
        DateTimeOffset.TryParse(Text(e, name), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at) ? at : default;

    private static string OneLine(string text, int limit) => Cut(string.Join(' ', Lines(text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)), limit);

    private static string Lines(string text) =>
        Cut(new string(text.Replace("\r\n", "\n").Where(c => c is '\n' or '\t' || !char.IsControl(c)).ToArray()).Trim(), MaxText);

    private static string Cut(string text, int limit)
    {
        if (text.Length <= limit) return text;
        var end = char.IsHighSurrogate(text[limit - 2]) ? limit - 2 : limit - 1;
        return text[..end].TrimEnd() + "…";
    }
}
