using System.Text.Json;

namespace BoosterAI;

/// <summary>One credential delivery per top-level Issueflow document. No generic host API.</summary>
internal sealed class IssueflowSession
{
    internal const string Dashboard = "https://solwation.github.io/github-dashboard/";
    internal const string IdentifyHost = """
        if (window === window.top && location.origin === 'https://solwation.github.io' &&
            location.pathname === '/github-dashboard/' && !location.search) {
          Object.defineProperty(window, 'BoosterAI', { value: Object.freeze({ version: 1 }) });
        }
        """;

    // Match the browser's canonical document URL, allowing only in-page workspace anchors.
    internal static bool IsDashboard(string url) =>
        url == Dashboard || url.StartsWith(Dashboard + "#", StringComparison.Ordinal);

    private bool _ready;
    internal void BeginNavigation() => _ready = true;

    internal string? Reply(string source, string current, string json, string? token)
    {
        if (!_ready || json != "\"issueflow:ready:1\"" || string.IsNullOrEmpty(token)
            || !IsDashboard(source) || !IsDashboard(current)) return null;
        _ready = false;
        return $$"""{"type":"boosterai:session:1","token":"{{JsonEncodedText.Encode(token)}}"}""";
    }
}
