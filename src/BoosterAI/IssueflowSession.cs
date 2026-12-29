using System.Text.Json;
using System.Text.RegularExpressions;

namespace BoosterAI;

/// <summary>#756: a dashboard page to show in its own window: the dashboard address with a <c>#popup/</c> hash, its title and wanted size.</summary>
internal sealed record IssueflowPopup(string Url, string Title, double Width, double Height);

/// <summary>#766: a notification the dashboard showed, as plain text; <paramref name="Tag"/> names its event.</summary>
internal sealed record IssueflowNotice(string Title, string Body, string Tag, DateTimeOffset At);

/// <summary>
/// One credential delivery per top-level Issueflow document, and the dashboard's two popup requests (#756). No generic host API.
/// </summary>
internal sealed partial class IssueflowSession
{
    internal const string Dashboard = "https://solwation.github.io/github-dashboard/";
    // #756: `popups: 1` tells the dashboard this host opens issueflow:popup:1 windows; older hosts lack it and keep in-page popups.
    internal const string IdentifyHost = """
        if (window === window.top && location.origin === 'https://solwation.github.io' &&
            location.pathname === '/github-dashboard/' && !location.search) {
          Object.defineProperty(window, 'BoosterAI', { value: Object.freeze({ version: 1, popups: 1 }) });
        }
        """;

    // Match the browser's canonical document URL, allowing only in-page workspace anchors.
    internal static bool IsDashboard(string url) =>
        url == Dashboard || url.StartsWith(Dashboard + "#", StringComparison.Ordinal);

    // Issueflow renders the calibrated forecast on both cards and compact rows. Match the exact GitHub URL:
    // issue numbers alone are ambiguous on a board with multiple repositories. Never read arbitrary issue content.
    internal static string TimeScript(string repository, int number)
    {
        var url = FormattableString.Invariant($"https://github.com/{repository}/issues/{number}");
        return $$"""
            (() => {
              if (location.href.split('#')[0] !== '{{Dashboard}}') return null;
              const url = "{{JsonEncodedText.Encode(url)}}".toLowerCase();
              for (const link of document.querySelectorAll('a.card-issue-link[href], a.row-number[href]')) {
                if (link.href.toLowerCase() !== url) continue;
                const item = link.closest('.issue-card.progress, .issue-row.progress');
                const time = item?.querySelector('.issue-time-remaining');
                if (!time) continue;
                const text = time.classList.contains('overdue') ? time.title : time.querySelector('.issue-time-remaining-label')?.textContent;
                if (text) return text.trim().slice(0, 300);
              }
              return null;
            })()
            """;
    }

    internal static string? TimeLabel(string json)
    {
        if (json.Length > 2048) return null;
        try
        {
            using var result = JsonDocument.Parse(json);
            if (result.RootElement.ValueKind != JsonValueKind.String) return null;
            var text = result.RootElement.GetString()?.Trim();
            return text is { Length: > 0 and <= 300 } && !text.Any(char.IsControl) ? text : null;
        }
        catch (JsonException) { return null; }
    }

    private bool _ready;
    internal void BeginNavigation() => _ready = true;

    internal string? Reply(string source, string current, string json, string? token)
    {
        if (!_ready || json != "\"issueflow:ready:1\"" || string.IsNullOrEmpty(token)
            || !IsDashboard(source) || !IsDashboard(current)) return null;
        _ready = false;
        return $$"""{"type":"boosterai:session:1","token":"{{JsonEncodedText.Encode(token)}}"}""";
    }

    /// <summary>The size the dashboard's popup gets when it asks for none, and the limits of what it may ask for (CSS pixels).</summary>
    internal const double PopupWidth = 720, PopupHeight = 820, PopupMinWidth = 320, PopupMinHeight = 240, PopupMaxWidth = 2400, PopupMaxHeight = 1600;
    internal const int PopupTitleLength = 200;

    [GeneratedRegex("^#popup(?:/[A-Za-z0-9._~-]{1,100}){1,8}$")]
    private static partial Regex PopupRoute();

    /// <summary>
    /// #756: <c>{"type":"issueflow:popup:1","route":"#popup/…","title":…,"width":…,"height":…}</c> from a dashboard document asks
    /// for that route of the dashboard in its own window. Anything else, or from another document, is null. The title is plain
    /// text (no control characters, at most <see cref="PopupTitleLength"/>); a missing or invalid size takes the default, and a
    /// size out of range is clamped.
    /// </summary>
    internal static IssueflowPopup? Popup(string source, string current, string json)
    {
        if (!IsDashboard(source) || !IsDashboard(current) || json.Length > 4096) return null;
        try
        {
            using var message = JsonDocument.Parse(json);
            var root = message.RootElement;
            if (root.ValueKind != JsonValueKind.Object || Text(root, "type") != "issueflow:popup:1"
                || Text(root, "route") is not { } route || !PopupRoute().IsMatch(route)) return null;
            var title = new string((Text(root, "title") ?? "").Where(c => !char.IsControl(c)).ToArray()).Trim();
            if (title.Length > PopupTitleLength) title = title[..PopupTitleLength].TrimEnd();
            return new(Dashboard + route, title.Length > 0 ? title : "Issueflow",
                Size(root, "width", PopupWidth, PopupMinWidth, PopupMaxWidth), Size(root, "height", PopupHeight, PopupMinHeight, PopupMaxHeight));
        }
        catch (JsonException) { return null; }
    }

    /// <summary>#756: <c>"issueflow:close:1"</c> from a dashboard document asks to close the popup window that shows it.</summary>
    internal static bool IsClose(string source, string current, string json) =>
        json == "\"issueflow:close:1\"" && IsDashboard(source) && IsDashboard(current);

    /// <summary>#766: only the dashboard's own origin may show notifications; the page shown must be the dashboard.</summary>
    internal static bool MayNotify(string origin, string current) =>
        origin.TrimEnd('/') == "https://solwation.github.io" && IsDashboard(current);

    /// <summary>A web notification from the dashboard as plain text, or null when it comes from elsewhere or has no title.</summary>
    internal static IssueflowNotice? Notice(string origin, string current, string? title, string? body, string? tag, DateTimeOffset at)
    {
        if (!MayNotify(origin, current)) return null;
        static string Clean(string? text, int limit)
        {
            var clean = new string((text ?? "").Replace("\r\n", "\n").Where(c => c == '\n' || !char.IsControl(c)).ToArray()).Trim();
            return clean.Length <= limit ? clean : clean[..limit].TrimEnd() + "…";
        }
        var heading = Clean(title, 200).Replace('\n', ' ');
        return heading.Length == 0 ? null : new(heading, Clean(body, 600), Clean(tag, 300), at);
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double Size(JsonElement root, string name, double fallback, double min, double max) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var size)
            && double.IsFinite(size) && size > 0 ? Math.Clamp(size, min, max) : fallback;
}
