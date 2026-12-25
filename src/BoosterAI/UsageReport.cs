using System.Globalization;

namespace BoosterAI;

/// <summary>
/// The usage report to a tab's agent (#535): what is left of its account's plan quota and how large its context is when it starts, and
/// again at an interval while it works, then with what the tab used meanwhile. It goes the same way as the save notice (#275,
/// <see cref="QuotaSaveNotices"/>): left beside the status channel and added to the agent's next boosterai_status or boosterai_ask
/// result, so it is never typed into the terminal, never wakes an idle agent and says it comes from BoosterAI, not from the user.
/// </summary>
public static class UsageReports
{
    public const int DefaultMinutes = 15, MinMinutes = 5, MaxMinutes = 240;
    public static int Minutes(int minutes) => Math.Clamp(minutes, MinMinutes, MaxMinutes);

    /// <summary>The report at a start waits this long for the account's first quota reading; after that it says unknown.</summary>
    public static readonly TimeSpan WaitForLimits = TimeSpan.FromSeconds(60);

    /// <summary>A quota reading older than this is given with its age.</summary>
    private static readonly TimeSpan Fresh = TimeSpan.FromMinutes(2);

    internal const string IdPrefix = "usage-";

    /// <summary>What the tab used since the last report; <paramref name="Tokens"/> null: not measurable. <paramref name="AtLeast"/>: some of the history could not be read.</summary>
    public sealed record Used(TimeSpan Since, long? Tokens, bool AtLeast = false);

    /// <summary>The report, in English like the other prompts. Short, only facts and no request; unknown values are called unknown.</summary>
    public static string Message(AccountLimits limits, int? contextTokens, int? compactTokens, DateTimeOffset now, bool fable = false, Used? used = null)
    {
        var current = limits.AsOf(now);
        string Window(string name, LimitWindow? w) => w is null ? $"{name} unknown"
            : $"{name} {Percent(LimitPercent.Remaining(w.UsedPercent))}% left" + (w.ResetsAt is { } at && at > now ? $" (resets in {QuotaSaveNotices.Span(at - now)})" : "");
        // A plan without a 5 h window has none to report; before the first reading both are unknown.
        var windows = new List<string>();
        if (current.Session is not null || current.Week is null) windows.Add(Window("5-hour", current.Session));
        windows.Add(Window("weekly", current.Week));
        if (fable && current.Fable is not null) windows.Add(Window("Fable weekly", current.Fable));
        var text = "Usage report, for information only: no reply or action is needed. Quota of this tab's account, shared by all its tabs: " + string.Join(", ", windows);
        if (current.Credits is { Available: true }) text += ", with credits after that";
        if ((current.Session is not null || current.Week is not null) && current.At is { } read && now - read > Fresh)
            text += $"; read {QuotaSaveNotices.Span(now - read)} ago";
        text += ". Context window: " + (contextTokens is { } size ? $"about {Count(size)} tokens (estimate)" : "unknown");
        if (compactTokens is { } compact && (contextTokens is null || compact < contextTokens)) text += $", compacted automatically at {Count(compact)}";
        text += ".";
        if (used is not null)
            text += $" Used in this tab's folder since the last report {QuotaSaveNotices.Span(used.Since)} ago: "
                + (used.Tokens is { } tokens ? $"{(used.AtLeast ? "at least " : "")}{Count(tokens)} tokens, cached input included." : "unknown.");
        return text;
    }

    private static string Percent(double value) => Math.Round(value, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture);
    private static string Count(long value) => value.ToString("N0", CultureInfo.InvariantCulture);
}

/// <summary>Where a tab's reports stand: which start of its CLI they belong to, when it was first seen, and the last report.</summary>
internal sealed record UsageReportMark(TabTrack Track, long? CliStart, DateTimeOffset Seen, DateTimeOffset? Sent);

public sealed partial class TabViewModel
{
    internal UsageReportMark? UsageReport { get; set; }
}

public sealed partial class MainViewModel
{
    /// <summary>Settings → General (#535): tell the agents how much quota and context they have, at start and while they work.</summary>
    public bool AgentUsageReport { get => _cfg.AgentUsageReport; set { _cfg.AgentUsageReport = value; Raise(); } }
    public decimal? AgentUsageReportMinutes
    {
        get => UsageReports.Minutes(_cfg.AgentUsageReportMinutes);
        set { if (value is { } v) _cfg.AgentUsageReportMinutes = UsageReports.Minutes((int)Math.Round(v)); Raise(); }
    }

    private readonly HashSet<(string Agent, string Key)> _usageReading = [];

    /// <summary>The last token reading for the reports (tests wait for it).</summary>
    internal Task UsageReportTask { get; private set; } = Task.CompletedTask;

    /// <summary>After a status poll: the start report of every tab whose CLI is new, and the interval report of the tabs that work.</summary>
    internal void UpdateUsageReports(IEnumerable<(TabViewModel Tab, TabLog? Log)> tabs)
    {
        var now = LimitsClock();
        var due = new List<TabViewModel>();
        foreach (var (tab, log) in tabs)
        {
            if (tab is not { IsRunning: true, LaunchedAs: { } launched, Session: not null, Track: { } track }
                || QuotaSaveNotices.RouteFor(launched, track) != QuotaSaveNotices.Route.Channel) { tab.UsageReport = null; continue; }
            var start = log?.CliStartAt;
            if (tab.UsageReport is not { } mark || mark.Track.Id != track.Id || mark.Track.Dir != track.Dir || mark.CliStart != start)
                tab.UsageReport = mark = new(track, start, now, null);
            if (!_cfg.AgentUsageReport) continue;
            var limits = UsageReportLimits(launched);
            if (mark.Sent is not { } sent)
            {
                if (limits is { Session: null, Week: null } && AccountLimitsProbe.Supports(launched.Llm) && now - mark.Seen < UsageReports.WaitForLimits) continue;
                SendUsageReport(tab, limits, now, null);
            }
            else if (now - sent >= TimeSpan.FromMinutes(UsageReports.Minutes(_cfg.AgentUsageReportMinutes)) && tab.Activity is Activity.Busy or Activity.Working) due.Add(tab);
        }
        foreach (var account in due.GroupBy(t => (t.LaunchedAs!.Llm, Key: t.LaunchedAs!.AccountDirectory ?? "")))
            if (_usageReading.Add(account.Key)) UsageReportTask = ReportUsedAsync(account.Key.Llm, account.Key.Key, [.. account]);
    }

    private AccountLimits UsageReportLimits(TabConfig launched) =>
        Accounts.Supports(launched.Llm) && AccountsEditor(launched.Llm) is { } editor
            ? SelectedLimits(editor, launched.Llm, launched.AccountDirectory ?? "", includeFable: launched.Llm == "claude") : AgentLimitsOf(launched.Llm);

    /// <summary>Reads what the account's tabs used (off the UI thread, once for all of them), then reports to those that still run the same CLI.</summary>
    private async Task ReportUsedAsync(string agent, string key, IReadOnlyList<TabViewModel> due)
    {
        try
        {
            var marks = due.Select(t => t.UsageReport).ToArray();
            var report = TokenReport.Without(TokenReportState.Unsupported);
            if (TokenStatistics.Supports(agent))
            {
                var others = AccountsEditor(agent)?.Rows.Select(r => r.Key).Where(k => k != key).ToList() ?? [];
                var folders = due.Select(t => new TokenTab(t.Name.Trim(), PathMapping.ToWslPath(t.LaunchedAs!.Directory))).ToArray();
                // Only what was written after the oldest report sent to these tabs counts.
                var since = marks.Min(m => m!.Sent!.Value);
                try { report = await ReadTokenStatistics(_cfg.WslDistro, agent, key, others, folders, LimitsClock(), since); }
                catch (Exception e) when (e is not OutOfMemoryException) { report = TokenReport.Without(TokenReportState.Unavailable); }
            }
            if (_disposed || !_cfg.AgentUsageReport) return;
            var now = LimitsClock();
            for (var i = 0; i < due.Count; i++)
            {
                var tab = due[i];
                if (marks[i] is not { Sent: { } sent } mark || !ReferenceEquals(tab.UsageReport, mark) || tab is not { IsRunning: true, LaunchedAs: { } launched }) continue;
                var index = i;
                long? tokens = report.State is TokenReportState.Available or TokenReportState.Partial
                    ? report.Readings.Where(r => r.Tab == index && r.At > sent).Sum(r => r.Total) : null;
                SendUsageReport(tab, UsageReportLimits(launched), now, new(now - sent, tokens, report.State == TokenReportState.Partial));
            }
        }
        finally { _usageReading.Remove((agent, key)); }
    }

    private void SendUsageReport(TabViewModel tab, AccountLimits limits, DateTimeOffset now, UsageReports.Used? used)
    {
        if (tab is not { LaunchedAs: { } launched, Session: { } session, Track: { } track, UsageReport: { } mark }) return;
        // An unread save notice (#275) matters more than a report and stays; the report comes at a later poll.
        if (tab.SaveNotice is { NoticeId: { } notice } && tab.Channel.NoticeRead != notice && session.HasNotice(track.Id)) return;
        var context = KnownContextTokens(launched.Llm, launched.Model, launched.AccountDirectory);
        var text = UsageReports.Message(limits, context, launched.CompactTokens, now, launched.Llm == "claude" && ClaudeFableUsage.IsFableModel(launched.Model), used);
        bool sent;
        try { sent = session.SendNotice(track.Id, UsageReports.IdPrefix + now.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture), text); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { sent = false; }
        if (sent) tab.UsageReport = mark with { Sent = now };
    }
}
