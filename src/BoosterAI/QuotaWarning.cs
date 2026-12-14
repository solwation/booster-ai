using System.Collections.ObjectModel;

namespace BoosterAI;

/// <summary>
/// One low-quota warning (#211): which agent/account/window is nearly used up, how much is left and when it resets.
/// <paramref name="Credits"/>: the account has credits (#293), so the agent goes on with them once the window is used up.
/// </summary>
public sealed record QuotaWarning(string Agent, string? Account, string Window, double RemainingPercent, DateTimeOffset ResetsAt, bool Credits = false)
{
    /// <summary>Identity of the notice: a newer warning for the same agent, account and window replaces the older one.</summary>
    public string Key => Agent + "\0" + Account + "\0" + Window;

    /// <summary>The used share, for the text (#369); the threshold logic works on the remaining one.</summary>
    public double UsedPercent => Math.Round(100 - RemainingPercent, 1);

    /// <summary>"claude (Privat), 5 h: 96 % använt, återställs om 1 h 10 min (15:30)" (#208 times).</summary>
    public string Text(DateTimeOffset now)
    {
        var who = Account is { Length: > 0 } ? Loc.Format("quota.warn.who", Agent, Account) : Agent;
        var text = Loc.Format("quota.warn.text", who, Window, Loc.Format("account.limit.usedShort", LimitPercent.Text(UsedPercent)),
            LimitText.Resets(ResetsAt, now));
        return Credits ? Loc.Format("quota.warn.credits", text) : text;
    }
}

/// <summary>A quota that is back (#239): a window that warned (or was used up) has reset or risen to the threshold or above.</summary>
public sealed record QuotaRecovery(string Agent, string? Account, string Window, double RemainingPercent)
{
    public double UsedPercent => Math.Round(100 - RemainingPercent, 1);

    /// <summary>"Nu har din claude (Privat) fått fler tokens: 5 h, 20 % använt".</summary>
    public string Text()
    {
        var who = Account is { Length: > 0 } ? Loc.Format("quota.warn.who", Agent, Account) : Agent;
        return Loc.Format("quota.back.text", who, Window, Loc.Format("account.limit.usedShort", LimitPercent.Text(UsedPercent)));
    }
}

/// <summary>What one reading changed: windows that newly warn and windows that are back.</summary>
public sealed record QuotaChanges(IReadOnlyList<QuotaWarning> Warnings, IReadOnlyList<QuotaRecovery> Recoveries);

/// <summary>
/// Decides when a plan window crosses below the warning threshold (#211), pure and testable. A window warns once per agent, account and
/// window instance: the same reset time never warns again while it stays below the threshold. It re-arms when the quota is at or above
/// the threshold again or when the window has reset (a different reset time). An unknown or expired window changes nothing.
/// A window that has warned and then shows a reading at or above the threshold has recovered (#239), reported once; a clock-only reset
/// (an expired window) never counts until a reading confirms it. A used-up window on an account with credits (#293) never warns:
/// the agent keeps working on credits, so "the quota is out" would be a false alarm; it changes nothing until the window resets.
/// </summary>
public sealed class QuotaWarnings(bool atThreshold = false)
{
    /// <summary>
    /// <paramref name="atThreshold"/>: a share left equal to the threshold already counts as below it (the save notice of #275 at
    /// "about 1 %", where readings in whole percent would otherwise jump from 1 % straight to 0 %).
    /// </summary>
    private readonly bool _atThreshold = atThreshold;

    public const int MinPercent = 1;
    public const int MaxPercent = 50;
    public const int DefaultPercent = 5;

    /// <summary>Reset times of one window that differ by less than this are the same window (readings round differently).</summary>
    private static readonly TimeSpan SameWindow = TimeSpan.FromMinutes(10);

    private readonly Dictionary<string, DateTimeOffset> _warned = [];
    private readonly object _lock = new();

    public static int Normalize(int percent) => Math.Clamp(percent, MinPercent, MaxPercent);

    /// <summary>The settings state the thresholds as the used share (#369); the checks below still work on the remaining one.</summary>
    public const int MinUsedPercent = 100 - MaxPercent;
    public const int MaxUsedPercent = 100 - MinPercent;

    public static int NormalizeUsed(int percent) => Math.Clamp(percent, MinUsedPercent, MaxUsedPercent);

    /// <summary>The remaining-share threshold of a used-share setting: "warn at 80 % used" is "warn below 20 % left".</summary>
    public static int RemainingThreshold(int usedPercent) => 100 - NormalizeUsed(usedPercent);

    /// <summary>
    /// A reading for one agent/account: the warnings that are new now, 5 h window first. <paramref name="account"/> is the account's name when
    /// the agent has several, else null. Remaining share is the displayed one (<see cref="LimitPercent"/>, one decimal below 3 %), so the text never contradicts the threshold.
    /// </summary>
    public IReadOnlyList<QuotaWarning> Update(string agent, string accountKey, string? account, AccountLimits limits, DateTimeOffset now, int thresholdPercent) =>
        Evaluate(agent, accountKey, account, limits, now, thresholdPercent).Warnings;

    /// <summary>
    /// Like <see cref="Update"/>, and also the windows that have recovered since they warned. <paramref name="warn"/> false (#541: no tab runs
    /// on the account): nothing warns and nothing counts as warned, so the warning comes with the first reading after a tab has started.
    /// </summary>
    public QuotaChanges Evaluate(string agent, string accountKey, string? account, AccountLimits limits, DateTimeOffset now, int thresholdPercent, bool warn = true)
    {
        limits = limits.AsOf(now);
        var threshold = Normalize(thresholdPercent);
        var result = new List<QuotaWarning>();
        var back = new List<QuotaRecovery>();
        var session = Loc.Format("account.limit.hours", Loc.Number((limits.Session?.Minutes ?? 300) / 60.0, "0.#"));
        var credits = limits.Credits?.Available == true;
        Check(agent, accountKey, account, session, limits.Session, threshold, credits, warn, result, back);
        Check(agent, accountKey, account, Loc.Get("account.limit.week"), limits.Week, threshold, credits, warn, result, back);
        return new QuotaChanges(result, back);
    }

    private void Check(string agent, string accountKey, string? account, string label, LimitWindow? window, int threshold, bool credits, bool warn,
        List<QuotaWarning> result, List<QuotaRecovery> back)
    {
        if (window?.ResetsAt is not { } resetsAt) return;
        if (credits && window.UsedPercent >= 100) return; // #293: on credits, not stopped
        var key = agent + "\0" + accountKey + "\0" + (label == Loc.Get("account.limit.week") ? "week" : "session");
        var remaining = LimitPercent.Remaining(window.UsedPercent);
        lock (_lock)
        {
            if (_atThreshold ? remaining > threshold : remaining >= threshold)
            {
                if (_warned.Remove(key)) back.Add(new QuotaRecovery(agent, account, label, remaining));
                return;
            }
            if (!warn) return;
            if (_warned.TryGetValue(key, out var seen) && (resetsAt - seen).Duration() < SameWindow) return;
            _warned[key] = resetsAt;
        }
        result.Add(new QuotaWarning(agent, account, label, remaining, resetsAt, credits));
    }
}

/// <summary>
/// A quota warning in the main window's non-modal bar until it is closed (#211). <paramref name="source"/>: its agent id and account key;
/// the bar shows only while a tab runs on them (#541).
/// </summary>
public sealed class QuotaNotice(QuotaWarning warning, string text, (string Cli, string Key)? source = null) : Observable
{
    private bool _isShown = true;
    public (string Cli, string Key)? Source { get; } = source;
    public bool IsShown { get => _isShown; set { if (_isShown == value) return; _isShown = value; Raise(); } }
    public QuotaWarning Warning { get; } = warning;
    public string Text { get; } = text;
}

/// <summary>The open quota notices, newest last; one notice per agent/account/window and a few at most.</summary>
public sealed class QuotaNotices
{
    public const int Max = 4;
    public ObservableCollection<QuotaNotice> Items { get; } = [];

    public void Show(QuotaWarning warning, DateTimeOffset now, (string Cli, string Key)? source = null)
    {
        var old = Items.FirstOrDefault(n => n.Warning.Key == warning.Key);
        if (old is not null) Items.Remove(old);
        Items.Add(new QuotaNotice(warning, warning.Text(now), source));
        // A hidden one gives way first, so it never pushes out one the user sees.
        while (Items.Count > Max) Items.Remove(Items.FirstOrDefault(n => !n.IsShown) ?? Items[0]);
    }

    public void Close(QuotaNotice notice) => Items.Remove(notice);
}
