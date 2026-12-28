using System.Globalization;
using System.Text.Json;

namespace BoosterAI;

/// <summary>One plan window (#199): how much of it is used and when it starts over. <see cref="Minutes"/> is its length when the agent says.</summary>
public sealed record LimitWindow(double UsedPercent, DateTimeOffset? ResetsAt, int? Minutes = null);

/// <summary>Codex's credits beside the plan windows (#199), as its last turn reported them.</summary>
public sealed record LimitCredits(bool HasCredits, bool Unlimited, string? Balance)
{
    /// <summary>The account can go on past a used-up window (#293): it has credits, or unlimited ones.</summary>
    public bool Available => HasCredits || Unlimited;

    /// <summary>Claude's usage credits (#428): the amount spent this month and the monthly cap, in <see cref="Currency"/>; null for Codex.</summary>
    public decimal? Used { get; init; }
    public decimal? Limit { get; init; }
    public string? Currency { get; init; }
}

/// <summary>
/// A spend limit in money (#294): Claude Code's status line passes <c>rate_limits.spend_limit</c> (used share, reset time and, in USD,
/// the amount used and the cap) when it is signed in through an enterprise gateway with a spend cap. <see cref="UsedUsd"/> and
/// <see cref="LimitUsd"/> are null when Claude gave only the share; <see cref="Period"/> is its period ("monthly", ...) when given.
/// </summary>
public sealed record LimitSpend(double UsedPercent, DateTimeOffset? ResetsAt, decimal? UsedUsd = null, decimal? LimitUsd = null, string? Period = null);

/// <summary>
/// What BoosterAI last read about an account's plan limits (#199). A window that is null is unknown: never read, missing, invalid or
/// already reset. <see cref="At"/> is when the agent reported the values (not when BoosterAI read them); null when nothing was read.
/// </summary>
public sealed record AccountLimits(LimitWindow? Session, LimitWindow? Week, LimitCredits? Credits, DateTimeOffset? At)
{
    public static readonly AccountLimits Unknown = new(null, null, null, null);

    /// <summary>
    /// True when a known session window was dropped by <see cref="AsOf"/> because its reset time passed (#214): the account was
    /// read, but the old level no longer applies, so the UI says "Troligen återställd" instead of "Okänd".
    /// </summary>
    public bool SessionReset { get; init; }

    /// <summary>The same for the weekly window (#214).</summary>
    public bool WeekReset { get; init; }

    /// <summary>
    /// True when the agent reported its windows but has no 5 h window at all (#231): Codex plans that report only the week leave
    /// <c>secondary</c> null. Not unknown: the UI says "ingen 5 h-gräns" or hides the window, never "Okänd". Kept by <see cref="AsOf"/>.
    /// </summary>
    public bool SessionAbsent { get; init; }

    /// <summary>The same for the weekly window (#231).</summary>
    public bool WeekAbsent { get; init; }

    public LimitWindow? Fable { get; init; }

    internal QuotaReadStatus RefreshStatus { get; init; }
    internal string RefreshNote => RefreshStatus is QuotaReadStatus.Unchecked or QuotaReadStatus.Current ? ""
        : "\n" + Loc.Get("account.limit.refresh." + RefreshStatus.ToString().ToLowerInvariant());

    /// <summary>Claude's spend limit (#294); null when the account has none or it was not reported.</summary>
    public LimitSpend? Spend { get; init; }

    /// <summary>
    /// Drops the windows whose reset time has passed: their old percentage says nothing about the new window. A dropped window is
    /// remembered as reset (<see cref="SessionReset"/>, <see cref="WeekReset"/>). A window still running keeps its last known level,
    /// however old the reading (#214). A known percentage without a reported reset time stays known; no reset time is invented.
    /// </summary>
    public AccountLimits AsOf(DateTimeOffset now) => this with
    {
        Session = Session is { } s && !(s.ResetsAt <= now) ? s : null,
        Week = Week is { } w && !(w.ResetsAt <= now) ? w : null,
        Fable = Fable?.ResetsAt <= now ? null : Fable,
        Spend = Spend?.ResetsAt <= now ? null : Spend,
        SessionReset = SessionReset || Session is { } rs && rs.ResetsAt <= now,
        WeekReset = WeekReset || Week is { } rw && rw.ResetsAt <= now,
    };

    /// <summary>
    /// A known window is used up (100 % or more) while the account has credits (#293): Codex then keeps working on credits, so the
    /// level is not "stopped". Read it on limits already passed through <see cref="AsOf"/>.
    /// </summary>
    public bool UsingCredits => Credits?.Available == true && (Session?.UsedPercent >= 100 || Week?.UsedPercent >= 100);

    /// <summary>Nothing known any more, but at least one window was read and has reset since (#214).</summary>
    public bool IsReset => Session is null && Week is null && (SessionReset || WeekReset);
}

/// <summary>
/// The one formatter for every plan-limit percentage (#217). A window shows whole numbers, except when less than
/// <see cref="DecimalBelow"/> % is left: then one decimal ("99,3 % använt" / "0,7 % kvar"), so the last stretch is not shown as 99/100 %.
/// 100 % used / 0 % left appear only when the reading is 100 or more; anything below is clamped to 99.9 % used / 0.1 % left.
/// Used and remaining always add up to 100 as displayed. The numbers are in the UI language's decimal separator (<see cref="Loc.Number"/>).
/// </summary>
public static class LimitPercent
{
    /// <summary>Below this much remaining (percent) one decimal is shown.</summary>
    public const double DecimalBelow = 3;

    /// <summary>The displayed used share: whole, or one decimal below <see cref="DecimalBelow"/> % left; 100 only for a reading of 100 or more.</summary>
    public static double Used(double used)
    {
        if (double.IsNaN(used) || used <= 0) return 0;
        if (used >= 100) return Math.Round(used, MidpointRounding.AwayFromZero); // Codex may exceed 100 (#199)
        if (100 - used < DecimalBelow) return Math.Min(Math.Round(used, 1, MidpointRounding.AwayFromZero), 99.9);
        return Math.Round(used, MidpointRounding.AwayFromZero);
    }

    /// <summary>The displayed remaining share (100 minus <see cref="Used"/>); internal: QuotaWarnings compares it to its threshold. The user sees the used share (#369).</summary>
    public static double Remaining(double used) => Math.Max(0, Math.Round(100 - Used(used), 1));

    /// <summary>The number text of an already displayed value: one decimal only when it has one.</summary>
    public static string Text(double shown) => Loc.Number(shown, Math.Abs(shown - Math.Round(shown)) > 1e-9 ? "0.0" : "0");

    public static string UsedText(double used) => Text(Used(used));
}

/// <summary>
/// The small plan-limit indicator beside an agent in the main window's Agent box (#200): the higher of the 5-hour and weekly use
/// as "62 %", a warning cue from <see cref="WarnAt"/> percent, and a tooltip with both windows. Null when no window is known.
/// <paramref name="Percent"/> is that higher use, rounded and kept within 0–100, for the closed box's meter (#202);
/// <see cref="UsedPercent"/> and <see cref="UsedCaption"/> give the used share for the status column (#207, #369).
/// <see cref="Rows"/> and <see cref="Age"/> are the status popup's limit table (#210).
/// </summary>
public sealed record LimitIndicator(string Caption, bool Warn, string Tip, string Name, IReadOnlyList<LimitRow> Rows, string Age = "", double Percent = 0)
{
    public const double WarnAt = 80;

    /// <summary>Value equality including <see cref="Rows"/>: agent choices compare their indicator to keep the selected entry (#202, #210).</summary>
    public bool Equals(LimitIndicator? other) => other is not null && Caption == other.Caption && Warn == other.Warn && Tip == other.Tip
        && Name == other.Name && Age == other.Age && Stale == other.Stale && Percent.Equals(other.Percent) && Rows.SequenceEqual(other.Rows)
        && UsingCredits == other.UsingCredits && CreditsText == other.CreditsText && SpendText == other.SpendText;

    public override int GetHashCode() => HashCode.Combine(Caption, Warn, Tip, Name, Age, Percent, Rows.Count);

    /// <summary>Used share of the tightest known window (0–100 %), for the status column (#207, #369).</summary>
    public double UsedPercent => Math.Clamp(Math.Round(Percent, 1), 0, 100);

    /// <summary>
    /// Localized used text for the status column (#207, #369): "62 % använt" (sv) or "62% used" (en); on credits (#293)
    /// "100 % använt · använder krediter".
    /// </summary>
    public string UsedCaption => UsingCredits
        ? Loc.Format("account.limit.usedShort.credits", LimitPercent.Text(UsedPercent))
        : Loc.Format("account.limit.usedShort", LimitPercent.Text(UsedPercent));

    /// <summary>The compact status column's used share (#209, #369): "62 %" (sv) or "62%" (en); "Krediter" / "Credits" on credits (#293).</summary>
    public string UsedShort => UsingCredits ? Loc.Get("account.limit.credits.short") : Loc.Format("account.limit.chip", LimitPercent.Text(UsedPercent));

    /// <summary>
    /// A used-up window while the account has credits (#293): the agent works on credits. <see cref="Warn"/> is then off, so the
    /// meters, status column and dot take the calmer credits style instead of the warning.
    /// </summary>
    public bool UsingCredits { get; init; }

    /// <summary>On credits (#293): "Använder krediter · Krediter: okänt antal" (the balance only when the agent reported one); else empty.</summary>
    public string CreditsText { get; init; } = "";

    /// <summary>
    /// Claude's spend limit in money (#294), for the popup's own line: "Utgiftsgräns: 12,40 $ av 50,00 $ (≈ 131 kr av 529 kr, kurs 27 nov)";
    /// empty without a spend limit or when Claude gave only its share.
    /// </summary>
    public string SpendText { get; init; } = "";

    /// <summary>The rows worth showing: a window the agent does not have (#287) is omitted.</summary>
    public IEnumerable<LimitRow> Visible => Rows.Where(r => !r.Absent);

    /// <remarks>
    /// <paramref name="includeFable"/>: the tab runs Fable, so its window counts toward the level. <paramref name="fableInfo"/> (#430):
    /// the tab runs another model; a known Fable window is listed last in the popup for information and changes nothing else.
    /// </remarks>
    public static LimitIndicator? For(AccountLimits limits, DateTimeOffset now, bool includeFable = false, bool fableInfo = false)
    {
        limits = limits.AsOf(now);
        var fable = includeFable ? limits.Fable : null;
        var known = new[] { limits.Session, limits.Week, fable }.OfType<LimitWindow>().Select(w => w.UsedPercent).ToList();
        if (limits.Spend is { } spent) known.Add(spent.UsedPercent); // #294: a spend cap stops the agent like a window
        if (known.Count == 0) return null;
        var percent = LimitPercent.Used(known.Max());
        // #293: a used-up window on an account with credits is not a stop; Codex keeps working on credits.
        var credits = limits.UsingCredits;
        var creditsText = credits ? Loc.Format("account.limit.credits.using.line", LimitText.Credits(limits.Credits)) : "";
        var warn = percent >= WarnAt && !credits;
        var number = LimitPercent.Text(percent);
        var session = Loc.Format("account.limit.hours", Loc.Number((limits.Session?.Minutes ?? 300) / 60.0, "0.#"));
        // A window the agent does not have (#287) is left out of the tooltip, not written as "no limit".
        var lines = new List<string> { Loc.Get("account.limit.title") };
        if (!limits.SessionAbsent) lines.Add(session + ": " + LimitText.Used(limits.Session, now, limits.SessionReset));
        if (!limits.WeekAbsent) lines.Add(Loc.Get("account.limit.week") + ": " + LimitText.Used(limits.Week, now, limits.WeekReset));
        if (includeFable) lines.Add(Loc.Get("account.limit.fable") + ": " + LimitText.Used(fable, now));
        if (limits.Spend is { } spend) lines.Add(Loc.Get("account.limit.spend") + ": " + LimitText.Spend(spend, now));
        if (credits) lines.Add(creditsText);
        if (limits.At is { } at) lines.Add(LimitText.Age(at, now));
        if (limits.RefreshNote.Length > 0) lines.Add(limits.RefreshNote.Trim());
        var name = Loc.Format("account.limit.chip.name", number)
            + (credits ? ", " + creditsText : percent >= 100 ? ", " + Loc.Get("account.limit.full") : warn ? ", " + Loc.Get("account.limit.near") : "");
        var covered = limits.Credits?.Available == true;
        var rows = new List<LimitRow>
        {
            LimitRow.For(session, limits.Session, now, limits.SessionReset, limits.SessionAbsent, covered),
            LimitRow.For(Loc.Get("account.limit.week"), limits.Week, now, limits.WeekReset, limits.WeekAbsent, covered),
        };
        if (includeFable) rows.Insert(1, LimitRow.For(Loc.Get("account.limit.fable"), fable, now));
        // #294: the spend limit is its own row after the windows, so the two meters under the agent keep their places.
        if (limits.Spend is { } cap) rows.Add(LimitRow.For(cap, now));
        if (fableInfo && !includeFable && limits.Fable is { } other) rows.Add(LimitRow.For(Loc.Get("account.limit.fable"), other, now));
        var age = limits.At is { } when ? LimitText.Age(when, now) : "";
        var stale = limits.At is { } old && now - old >= StaleAfter ? HumanTime.Since(old, now) : "";
        if (stale.Length > 0) name += ", " + age;
        var caption = Loc.Format(credits ? "account.limit.chip.credits" : "account.limit.chip", number);
        var spendText = limits.Spend is { } s && LimitText.SpendAmounts(s) is { } money ? Loc.Get("account.limit.spend") + ": " + money : "";
        return new LimitIndicator(caption, warn, string.Join("\n", lines), name, rows, age, Math.Clamp(percent, 0, 100))
            { Stale = stale, UsingCredits = credits, CreditsText = creditsText, SpendText = spendText };
    }

    /// <summary>A reading at least this old shows its time beside the level in the Agent list (#214): "62 % · i går 18:10".</summary>
    public static readonly TimeSpan StaleAfter = TimeSpan.FromHours(1);

    /// <summary>When an old reading was taken ("i går 18:10"), empty for a reading younger than <see cref="StaleAfter"/> (#214).</summary>
    public string Stale { get; init; } = "";

    /// <summary>
    /// What the Agent list says for a limit-capable agent or account without a known level (#214): "Troligen återställd" when every
    /// window it read has reset since, else "Okänd"; the tooltip gives the reason. <paramref name="reason"/> is why it is unknown.
    /// </summary>
    public static LimitNote Note(AccountLimits limits, DateTimeOffset now, string reason)
    {
        var raw = limits;
        limits = limits.AsOf(now);
        if (!limits.IsReset) return new(Loc.Get("account.limit.unknown"), Loc.Format("account.limit.note.unknown", reason) + limits.RefreshNote, false);
        var last = new[] { raw.Session, raw.Week }.OfType<LimitWindow>().ToList();
        var level = last.Count == 0 ? "" : Loc.Format("account.limit.usedShort", LimitPercent.UsedText(last.Max(w => w.UsedPercent)));
        var age = limits.At is { } at ? LimitText.Age(at, now) : Loc.Get("account.limit.never");
        return new(Loc.Get("account.limit.reset"), Loc.Format("account.limit.note.reset", level, age) + limits.RefreshNote, true);
    }
}

/// <summary>
/// One of the two thin meters under an agent's name (#219), "5 h" on top and "Vecka" below: filled to the window's use
/// (<paramref name="Percent"/>, 0 while <paramref name="Known"/> is false, which shows an empty, muted track). <paramref name="Warn"/> from 80 %.
/// </summary>
public sealed record LimitMeter(string Label, bool Known, double Percent, bool Warn, bool Absent = false, bool Credits = false)
{
    public static readonly LimitMeter Empty = new("", false, 0, false);
    public static LimitMeter From(LimitRow row) => new(row.Label, row.Known, row.Known ? row.Used : 0, row.Warn, row.Absent, row.Credits);
}

/// <summary>The Agent list's text for a limit-capable entry without a known level (#214): "Okänd" or "Troligen återställd", and why.</summary>
public sealed record LimitNote(string Caption, string Tip, bool Reset)
{
    public string Name => Loc.Format("account.limit.note.name", Caption);
}

/// <summary>
/// One window in the status popup's limit table (#210): "5 h", a meter of the used share, "62 % använt" and
/// "återställs om 2 h (15:00)" (#369: nothing shows the remaining share). An unknown window has only its label and "Okänd", or "Troligen återställd" once it has reset (#214). <see cref="Warn"/> from <see cref="LimitIndicator.WarnAt"/> % used.
/// <see cref="Text"/> is the used share, or the unknown text.
/// </summary>
public sealed record LimitRow(string Label, bool Known, double Used, string Text, string ResetText, bool Warn, string Name, bool Absent = false, bool Credits = false)
{
    /// <summary>
    /// <paramref name="absent"/> marks a window the agent does not have (#231, #287): the row is then not "Okänd", has no text and is
    /// not shown in the popup (<see cref="LimitIndicator.Visible"/>); it only keeps the meters' positions. <paramref name="credits"/>:
    /// the account has credits (#293), so a used-up window is <see cref="Credits"/> (the agent works on credits) instead of a warning.
    /// </summary>
    public static LimitRow For(string label, LimitWindow? window, DateTimeOffset now, bool reset = false, bool absent = false, bool credits = false)
    {
        if (window is null && absent) return new(label, false, 0, "", "", false, "", true);
        if (window is null)
        {
            var unknown = Loc.Get(reset ? "account.limit.reset" : "account.limit.unknown");
            return new(label, false, 0, unknown, "", false, label + ": " + unknown);
        }
        var used = LimitPercent.Used(window.UsedPercent);
        var onCredits = credits && used >= 100;
        var warn = used >= LimitIndicator.WarnAt && !onCredits;
        var usedText = Loc.Format("account.limit.usedShort", LimitPercent.Text(used));
        var resetText = window.ResetsAt is { } at ? Loc.Format("account.limit.resets", LimitText.Resets(at, now)) : "";
        var name = resetText.Length > 0 ? Loc.Format("account.limit.row.name", label, usedText, resetText) : $"{label}: {usedText}";
        if (warn) name += ", " + Loc.Get("account.limit.near");
        if (onCredits) name += ", " + Loc.Get("account.limit.credits.using");
        return new(label, true, Math.Clamp(used, 0, 100), usedText, resetText, warn, name, false, onCredits);
    }

    /// <summary>
    /// The spend limit's row (#294): its meter, share and reset like a window. The amounts are too long for the row; the popup shows
    /// them on their own line (<see cref="LimitIndicator.SpendText"/>) and the row's accessible name carries them.
    /// </summary>
    public static LimitRow For(LimitSpend spend, DateTimeOffset now)
    {
        var row = For(Loc.Get("account.limit.spend"), new LimitWindow(spend.UsedPercent, spend.ResetsAt), now);
        return LimitText.SpendAmounts(spend) is { } amounts ? row with { Name = row.Name + ", " + amounts } : row;
    }
}

/// <summary>The texts of the Accounts page's limit lines (#199): "37 % använt · återställs om 4 h 20 min (14:20)", "Okänd", credits and times.</summary>
public static class LimitText
{
    public static string Used(LimitWindow? window, DateTimeOffset now, bool reset = false) => window is null ? Loc.Get(reset ? "account.limit.reset" : "account.limit.unknown")
        : window.ResetsAt is { } at ? Loc.Format("account.limit.used", LimitPercent.UsedText(window.UsedPercent), Resets(at, now))
        : Loc.Format("account.limit.usedShort", LimitPercent.UsedText(window.UsedPercent));

    /// <summary>
    /// Codex's credits: unlimited, a balance, or none; empty when the agent reported nothing (Claude never does). The balance is in
    /// Codex's own credits, not money (#294: Codex's status shows it as "N credits"), so it is never converted to a currency. Like
    /// Codex, a balance that is not a positive number says nothing about the amount: "okänt antal".
    /// </summary>
    public static string Credits(LimitCredits? credits) => credits switch
    {
        null => "",
        { Unlimited: true } => Loc.Format("account.limit.credits", Loc.Get("account.limit.credits.unlimited")),
        // #428: Claude's monthly credits, "Krediter: 8,05 € av 50,00 € använda".
        { Used: { } used, Limit: { } cap, Currency: { } currency } => Loc.Format("account.limit.credits", Loc.Format("account.limit.credits.spent", Money.Of(used, cap, currency))),
        { HasCredits: true, Balance: { } balance } when CreditAmount(balance) is { } amount => Loc.Format("account.limit.credits", amount),
        // #293: an unknown balance is said as such, never guessed.
        { HasCredits: true } => Loc.Format("account.limit.credits", Loc.Get("account.limit.credits.unknown")),
        _ => Loc.Format("account.limit.credits", Loc.Get("account.limit.credits.none")),
    };

    /// <summary>A positive balance as a grouped number ("1 250", "12,5"); null for anything else.</summary>
    internal static string? CreditAmount(string balance) =>
        decimal.TryParse(balance.Trim(), NumberStyles.Number, CultureInfo.InvariantCulture, out var value) && value > 0
            ? Money.Number(value, value == Math.Round(value) ? 0 : value * 10 == Math.Round(value * 10) ? 1 : 2) : null;

    /// <summary>
    /// The spend limit (#294): "12,40 $ av 50,00 $ (≈ 131 kr av 527 kr, kurs 27 nov) · återställs …" with amounts, else
    /// "25 % använt · återställs …".
    /// </summary>
    public static string Spend(LimitSpend spend, DateTimeOffset now)
    {
        var used = SpendAmounts(spend) ?? Loc.Format("account.limit.usedShort", LimitPercent.UsedText(spend.UsedPercent));
        return spend.ResetsAt is { } at ? Loc.Format("account.limit.spend.line", used, Resets(at, now)) : used;
    }

    /// <summary>
    /// Codex's monthly credit limit (#297): "1 200 av 5 000 använda · återställs 1 dec 00:00" (en "1,200 of 5,000 used · resets …"),
    /// without the reset part when the server gave no time. Credits, never converted to a currency.
    /// </summary>
    public static string MonthlyCredits(MonthlyCredits monthly, DateTimeOffset now)
    {
        var used = Loc.Format("account.limit.monthly.used", CreditNumber(monthly.Used), CreditNumber(monthly.Limit));
        return monthly.ResetsAt is { } at ? Loc.Format("account.limit.spend.line", used, Resets(at, now)) : used;
    }

    /// <summary>The popup's own line (#297): "Krediter per månad: 1 200 av 5 000 använda · återställs …".</summary>
    public static string MonthlyCreditsLine(MonthlyCredits monthly, DateTimeOffset now) =>
        Loc.Get("account.limit.monthly") + ": " + MonthlyCredits(monthly, now);

    /// <summary>A number of credits, grouped in the UI language ("1 200", "1,200", "12,5"); zero is "0".</summary>
    internal static string CreditNumber(decimal value) =>
        Money.Number(value, value == Math.Round(value) ? 0 : value * 10 == Math.Round(value * 10) ? 1 : 2);

    /// <summary>"12,40 $ av 50,00 $ (≈ 131 kr av 529 kr, kurs 27 nov)" when Claude gave the amounts; null for only the share.</summary>
    public static string? SpendAmounts(LimitSpend spend) =>
        spend is { UsedUsd: { } used, LimitUsd: { } cap } ? Money.Of(used, cap, Currencies.Usd) : null;

    /// <summary>A reset time (#208): "om 1 h 10 min (15:30)" within 24 hours, else "i morgon 09:00", "fredag 10:00", "5 dec 10:00".</summary>
    public static string Resets(DateTimeOffset time, DateTimeOffset now) => HumanTime.Until(time, now);

    /// <summary>When the agent reported the values (#208): "avläst nyss", "avläst för 8 min sedan", "avläst i går 18:10".</summary>
    public static string Age(DateTimeOffset at, DateTimeOffset now) => Loc.Format("account.limit.as", HumanTime.Since(at, now));

    /// <summary>A reading older than this is not current: BoosterAI reads every five minutes, so at least one read is missing.</summary>
    internal static readonly TimeSpan CurrentFor = TimeSpan.FromMinutes(10);

    /// <summary>
    /// #782: why the levels are not current, and when they were read: a read is under way (at start, from the last run's saved values),
    /// or it failed and why. Empty for current levels, whichever source they came from.
    /// </summary>
    internal static string NotCurrent(AccountLimits limits, DateTimeOffset now)
    {
        if (limits.At is { } at && now - at < CurrentFor) return "";
        var why = limits.RefreshStatus switch
        {
            QuotaReadStatus.Authentication => Loc.Get("account.limit.old.authentication"),
            QuotaReadStatus.Unavailable => Loc.Get("account.limit.old.unavailable"),
            QuotaReadStatus.Failed => Loc.Get("account.limit.old.failed"),
            QuotaReadStatus.Unchecked => Loc.Get("account.limit.old.reading"),
            _ => "",
        };
        return limits.At is { } read ? (Loc.Format("account.limit.old.at", HumanTime.Since(read, now)) + " " + why).TrimEnd() : why;
    }
}

/// <summary>
/// Reads an account's plan limits in the tab's environment (#199, #206), like <see cref="AccountStatusProbe"/>: <c>bash -lic</c>,
/// through <c>wsl.exe</c> on Windows. Codex: the last <c>token_count</c> event of the newest rollout under <c>$CODEX_HOME/sessions</c>.
/// Claude and AGY: the snapshot that BoosterAI's status line (<see cref="ClaudeStatusLine"/>, <see cref="AgyStatusLine"/>) saved in
/// the account's directory. Only read: no network, no credentials. The script prints one projected JSON line, never file contents;
/// anything else is Unknown.
/// </summary>
public static class AccountLimitsProbe
{
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(12);
    internal const string Marker = "BOOSTER_LIMITS=";
    internal const string ManyMarker = "BOOSTER_LIMITS_ALL=";

    /// <summary>One account to read in a batched read (#493); a null directory is the agent's default account.</summary>
    public sealed record Request(string Llm, string? Directory);

    /// <summary>Agents BoosterAI can read plan or quota limits for (#199, #206): multi-account claude/codex and single-account agy.</summary>
    public static bool Supports(string llm) => llm is "claude" or "codex" or "agy";

    /// <summary>
    /// Python run by <see cref="Script"/>: argv[1] the agent, argv[2] the account's directory (the default account: the agent's
    /// variable or its usual directory). Reads at most the newest few rollouts' last 4 MB; prints the marker line once. With
    /// <c>--many</c> (<see cref="ScriptMany"/>, #493) it reads (agent, directory, codex state) triples in one process and prints one
    /// <see cref="ManyMarker"/> line with a JSON array; a Codex read whose newest rollouts match the state passed in answers
    /// <c>unchanged</c> without opening them.
    /// </summary>
    internal const string Reader = """
import hashlib, json, os, sys
def num(v):
    return v if isinstance(v, (int, float)) and not isinstance(v, bool) else None
def window(w, used, minutes):
    if w is None: return None  # not reported at all: stays null, so the reader can tell it from a window it cannot read (#231)
    if not isinstance(w, dict): return {}
    out = {'used': num(w.get(used)), 'resets_at': num(w.get('resets_at'))}
    if minutes: out['minutes'] = num(w.get(minutes))
    return out if out['used'] is not None else {}
def last_count(path):
    with open(path, 'rb') as f:
        f.seek(0, 2)
        size = f.tell()
        start = max(0, size - 4000000)
        f.seek(start)
        lines = f.read().split(b'\n')
    if start > 0: lines = lines[1:]
    for line in reversed(lines):
        if b'"token_count"' not in line: continue
        try: event = json.loads(line)
        except Exception: continue
        payload = event.get('payload') if isinstance(event, dict) else None
        if not isinstance(payload, dict) or payload.get('type') != 'token_count': continue
        limits = payload.get('rate_limits')
        if not isinstance(limits, dict): continue
        # #469: Codex also logs other limit buckets (limit_id 'premium', ...) with null windows, often as a session's last event;
        # only the plan's own bucket ('codex', or no id from older versions) carries the 5 h and weekly windows.
        bucket = limits.get('limit_id')
        if bucket is not None and bucket != 'codex': continue
        credits = limits.get('credits')
        out = {'at': event.get('timestamp') if isinstance(event.get('timestamp'), str) else None,
               'primary': window(limits.get('primary'), 'used_percent', 'window_minutes'),
               'secondary': window(limits.get('secondary'), 'used_percent', 'window_minutes')}
        if isinstance(credits, dict):
            balance = credits.get('balance')
            out['credits'] = {'has_credits': credits.get('has_credits') is True, 'unlimited': credits.get('unlimited') is True,
                              'balance': balance[:40] if isinstance(balance, str) else None}
        return out
    return None
def codex(home, hint=None):
    files = []
    stack = [os.path.join(home, 'sessions')]
    while stack and len(files) < 20000:
        try: entries = list(os.scandir(stack.pop()))
        except OSError: continue
        for e in entries:
            try:
                if e.is_dir(follow_symlinks=False): stack.append(e.path)
                elif e.name.startswith('rollout-') and e.name.endswith('.jsonl'):
                    st = e.stat()
                    files.append((st.st_mtime, e.path, st.st_size))
            except OSError: pass
    newest = sorted(files, reverse=True)[:5]
    # #493: the rollouts this read would open, by name, time and size; the same as last time means the same answer.
    state = hashlib.sha1(repr(newest).encode('utf-8', 'surrogateescape')).hexdigest()
    if hint == state: return {'unchanged': True, 'state': state}
    for _, path, _ in newest:
        try: found = last_count(path)
        except OSError: continue
        if found:
            found['state'] = state
            return found
    return {'state': state}
def snapshot(home):
    with open(os.path.join(home, 'boosterai-limits.json'), 'rb') as f: raw = f.read(65537)
    if len(raw) > 65536: return {}
    data = json.loads(raw)
    if not isinstance(data, dict): return {}
    out = {'at': num(data.get('captured_at')), 'five_hour': window(data.get('five_hour'), 'used_percentage', None),
           'seven_day': window(data.get('seven_day'), 'used_percentage', None)}
    spend = data.get('spend_limit')
    if isinstance(spend, dict) and num(spend.get('used_percentage')) is not None:
        out['spend_limit'] = {'used': spend['used_percentage'], 'resets_at': num(spend.get('resets_at')),
                              'used_usd': num(spend.get('used_usd')), 'limit_usd': num(spend.get('limit_usd')),
                              'period': spend['period'][:20] if isinstance(spend.get('period'), str) else None}
    return out
def read(agent, home, hint):
    try:
        if agent == 'codex': return codex(home or os.path.expanduser('~/.codex'), hint)
        if agent == 'agy': return snapshot(home or os.environ.get('BOOSTERAI_AGY_HOME') or os.path.expanduser('~/.gemini/antigravity-cli'))
        return snapshot(home or os.path.expanduser('~/.claude'))
    except Exception: return {}
args = sys.argv[1:]
if args and args[0] == '--many':
    rest = args[1:]
    print('BOOSTER_LIMITS_ALL=' + json.dumps([read(rest[i], rest[i + 1] or None, rest[i + 2] or None) for i in range(0, len(rest) - 2, 3)]))
else:
    print('BOOSTER_LIMITS=' + json.dumps(read(args[0], args[1] or None, None) if len(args) > 1 else {}))
""";

    /// <summary>The bash that runs <see cref="Reader"/>; the inner timeout keeps a slow disk from outliving the check.</summary>
    public static string Script(string llm, string? directory)
    {
        if (!Supports(llm)) throw new ArgumentException("The agent has no plan limits.", nameof(llm));
        var dir = directory is null ? "''" : Accounts.ShellPath(directory);
        return $"timeout -k 1 9 python3 - {llm} {dir} <<'PY'\n{Reader}\nPY";
    }

    public static System.Diagnostics.ProcessStartInfo Command(string distro, string llm, string? directory) =>
        OperatingSystem.IsWindows()
            ? Prerequisites.Hidden("wsl.exe", ["-d", distro, "--exec", "bash", "-lic", Script(llm, directory)])
            : Prerequisites.Hidden("bash", ["-lic", Script(llm, directory)]);

    /// <summary>
    /// The bash that reads several accounts in one process (#493). Every argument is quoted: directories as in
    /// <see cref="Script"/>, agents from <see cref="Supports"/>, and a Codex state only when it is a 40-digit hex digest.
    /// </summary>
    public static string ScriptMany(IReadOnlyList<(string Llm, string? Directory, string? State)> reads)
    {
        var args = new System.Text.StringBuilder();
        foreach (var (llm, directory, state) in reads)
        {
            if (!Supports(llm)) throw new ArgumentException("The agent has no plan limits.", nameof(reads));
            var hint = state is { Length: 40 } && state.All(char.IsAsciiHexDigitLower) ? state : "";
            args.Append(' ').Append(llm).Append(' ').Append(directory is null ? "''" : Accounts.ShellPath(directory))
                .Append(' ').Append(hint.Length == 0 ? "''" : hint);
        }
        return $"timeout -k 1 9 python3 - --many{args} <<'PY'\n{Reader}\nPY";
    }

    public static System.Diagnostics.ProcessStartInfo CommandMany(string distro, IReadOnlyList<(string Llm, string? Directory, string? State)> reads) =>
        OperatingSystem.IsWindows()
            ? Prerequisites.Hidden("wsl.exe", ["-d", distro, "--exec", "bash", "-lic", ScriptMany(reads)])
            : Prerequisites.Hidden("bash", ["-lic", ScriptMany(reads)]);

    /// <summary>One answer of a batched read: the limits, the Codex state to pass next time, and whether Codex saw no change.</summary>
    public readonly record struct Answer(AccountLimits Limits, string? State, bool Unchanged);

    /// <summary>
    /// The batched read's marker line as one answer per request, in order. A missing line, broken JSON or a different count is
    /// Unknown for every request; a broken element is Unknown for its own request.
    /// </summary>
    public static IReadOnlyList<Answer> ParseMany(IReadOnlyList<Request> requests, string? output)
    {
        var unknown = requests.Select(_ => new Answer(AccountLimits.Unknown, null, false)).ToList();
        var line = (output ?? "").Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith(ManyMarker, StringComparison.Ordinal));
        if (line is null || line.Length > 8192 * Math.Max(1, requests.Count)) return unknown;
        try
        {
            using var doc = JsonDocument.Parse(line[ManyMarker.Length..]);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Array || root.GetArrayLength() != requests.Count) return unknown;
            return root.EnumerateArray().Zip(requests, (e, r) =>
            {
                if (e.ValueKind != JsonValueKind.Object) return new Answer(AccountLimits.Unknown, null, false);
                var state = e.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.String ? st.GetString() : null;
                if (state is not { Length: 40 } || !state.All(char.IsAsciiHexDigitLower)) state = null;
                if (e.TryGetProperty("unchanged", out var u) && u.ValueKind == JsonValueKind.True)
                    return state is null ? new Answer(AccountLimits.Unknown, null, false) : new Answer(AccountLimits.Unknown, state, true);
                return new Answer(r.Llm == "codex" ? ParseCodex(e) : ParseClaude(e), state, false);
            }).ToList();
        }
        catch (JsonException) { return unknown; }
    }

    private static readonly Dictionary<(string Distro, string Llm, string Directory), (string State, AccountLimits Limits)> CodexCache = [];
    private static readonly Lock CodexCacheLock = new();

    /// <summary>
    /// Reads every request in one process (#493; blocking, bounded by <see cref="Limit"/>); call it off the UI thread. A Codex
    /// account whose newest rollouts did not change since its last read keeps that read's limits without opening them again.
    /// </summary>
    public static IReadOnlyList<AccountLimits> ReadMany(string distro, IReadOnlyList<Request> requests)
    {
        if (requests.Count == 0) return [];
        (string, string, string) Key(Request r) => (distro, r.Llm, r.Directory ?? "");
        List<(string Llm, string? Directory, string? State)> reads;
        lock (CodexCacheLock)
            reads = requests.Select(r => (r.Llm, r.Directory,
                r.Llm == "codex" && CodexCache.TryGetValue(Key(r), out var c) ? c.State : null)).ToList();
        var (started, code, output) = Prerequisites.Run(CommandMany(distro, reads), Limit);
        if (!started || code != 0) return requests.Select(_ => AccountLimits.Unknown).ToList();
        var answers = ParseMany(requests, output);
        lock (CodexCacheLock)
            return answers.Zip(requests, (a, r) =>
            {
                if (r.Llm != "codex") return a.Limits;
                if (a.Unchanged) return CodexCache.TryGetValue(Key(r), out var c) && c.State == a.State ? c.Limits : AccountLimits.Unknown;
                if (a.State is { } state) CodexCache[Key(r)] = (state, a.Limits);
                else CodexCache.Remove(Key(r));
                return a.Limits;
            }).ToList();
    }

    /// <summary>Runs the read (blocking, bounded by <see cref="Limit"/>); call it off the UI thread.</summary>
    public static AccountLimits Read(string distro, string llm, string? directory)
    {
        var (started, code, output) = Prerequisites.Run(Command(distro, llm, directory), Limit);
        return started && code == 0 ? Parse(llm, output) : AccountLimits.Unknown;
    }

    /// <summary>
    /// The script's marker line as limits. Startup files may print around it; a missing line, broken JSON or a field of the wrong
    /// type is Unknown for what it concerns, never zero. Expired windows are dropped later (<see cref="AccountLimits.AsOf"/>).
    /// </summary>
    public static AccountLimits Parse(string llm, string? output)
    {
        var line = (output ?? "").Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith(Marker, StringComparison.Ordinal));
        if (line is null || line.Length > 8192) return AccountLimits.Unknown;
        try
        {
            using var doc = JsonDocument.Parse(line[Marker.Length..]);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return AccountLimits.Unknown;
            return llm == "codex" ? ParseCodex(root) : ParseClaude(root);
        }
        catch (JsonException) { return AccountLimits.Unknown; }
    }

    private static AccountLimits ParseClaude(JsonElement root)
    {
        var at = Number(root, "at") is { } s && s > 0 ? FromSeconds(s) : null;
        return new AccountLimits(Window(root, "five_hour"), Window(root, "seven_day"), null, at) { Spend = Spend(root) };
    }

    /// <summary>
    /// Claude's spend limit (#294) from the snapshot: the used share is required; the amounts only count as a pair of non-negative
    /// USD numbers (Claude sends them only for a USD cap), so a lone or broken amount leaves just the share.
    /// </summary>
    private static LimitSpend? Spend(JsonElement root)
    {
        if (!root.TryGetProperty("spend_limit", out var s) || s.ValueKind != JsonValueKind.Object) return null;
        if (Number(s, "used") is not { } used || used < 0 || used > 1000) return null;
        var resets = Number(s, "resets_at") is { } r ? FromSeconds(r) : null;
        decimal? usd = Number(s, "used_usd") is { } u && u is >= 0 and < 1e9 ? (decimal)u : null;
        decimal? cap = Number(s, "limit_usd") is { } l && l is > 0 and < 1e9 ? (decimal)l : null;
        if (usd is null || cap is null) usd = cap = null;
        var period = s.TryGetProperty("period", out var p) && p.ValueKind == JsonValueKind.String ? Clean(p.GetString()) : null;
        return new LimitSpend(used, resets, usd, cap, period);
    }

    /// <summary>Codex names its windows primary and secondary; their length decides which is the short one and which the week.</summary>
    private static AccountLimits ParseCodex(JsonElement root)
    {
        LimitWindow? session = null, week = null;
        var unreadable = false; // a window is there but cannot be read or placed: then nothing is known to be absent
        foreach (var name in new[] { "primary", "secondary" })
        {
            if (root.TryGetProperty(name, out var slot) && slot.ValueKind == JsonValueKind.Null) continue; // not reported (#231)
            var placed = false;
            if (Window(root, name) is { Minutes: { } minutes } w)
            {
                if (minutes > 0 && minutes <= 24 * 60) { session ??= w; placed = true; }
                else if (minutes >= 6 * 24 * 60 && minutes <= 8 * 24 * 60) { week ??= w; placed = true; }
            }
            if (!placed && root.TryGetProperty(name, out _)) unreadable = true;
        }
        LimitCredits? credits = null;
        if (root.TryGetProperty("credits", out var c) && c.ValueKind == JsonValueKind.Object)
            credits = new LimitCredits(Bool(c, "has_credits"), Bool(c, "unlimited"),
                c.TryGetProperty("balance", out var b) && b.ValueKind == JsonValueKind.String && Clean(b.GetString()) is { } balance ? balance : null);
        DateTimeOffset? at = root.TryGetProperty("at", out var a) && a.ValueKind == JsonValueKind.String
            && DateTimeOffset.TryParse(a.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t) ? t : null;
        // #231: a window Codex does not report while another one was read is absent, not unknown (windows bind by length, not position).
        return new AccountLimits(session, week, credits, at) { SessionAbsent = !unreadable && session is null && week is not null, WeekAbsent = !unreadable && week is null && session is not null };
    }

    private static LimitWindow? Window(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var w) || w.ValueKind != JsonValueKind.Object) return null;
        if (Number(w, "used") is not { } used || used < 0 || used > 1000) return null;
        if (!w.TryGetProperty("resets_at", out var rawReset)) return null;
        var minutes = Number(w, "minutes") is { } m && m > 0 && m < int.MaxValue ? (int?)m : null;
        var reset = Number(w, "resets_at") is { } seconds ? FromSeconds(seconds) : null;
        if (reset is null && rawReset.ValueKind != JsonValueKind.Null) return null;
        return new LimitWindow(used, reset, minutes);
    }

    private static DateTimeOffset? FromSeconds(double seconds) =>
        seconds is > 0 and < 253402300799 ? DateTimeOffset.FromUnixTimeSeconds((long)seconds) : null;

    private static double? Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) && double.IsFinite(d) ? d : null;

    private static bool Bool(JsonElement e, string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    /// <summary>Single line, printable, bounded: the balance comes from a file and is only displayed.</summary>
    private static string? Clean(string? value)
    {
        var text = new string((value ?? "").Where(ch => !char.IsControl(ch)).ToArray()).Trim();
        return text.Length is 0 or > 40 ? null : text;
    }
}

/// <summary>
/// The status line BoosterAI gives its interactive Claude tabs (#199) through their <c>--settings</c> file. Claude passes the status
/// line JSON on stdin; the script saves only <c>rate_limits.five_hour</c>/<c>seven_day</c> (used percentage, reset time),
/// <c>rate_limits.spend_limit</c> when present (#294: used percentage, reset time, <c>used_usd</c>, <c>limit_usd</c>, period) and the
/// time to <c>boosterai-limits.json</c> in the account's directory (<c>$CLAUDE_CONFIG_DIR</c>, else <c>~/.claude</c>), then runs
/// the status line the user configured (project <c>.claude/settings.local.json</c>, <c>.claude/settings.json</c>, then the account's
/// <c>settings.json</c>) with the same stdin and prints its output, so the user's status line stays as it was. Without one it
/// prints nothing. Every step is bounded and a failure in it only skips that step.
/// </summary>
public static class ClaudeStatusLine
{
    /// <summary>The snapshot's file name in the account's directory; <see cref="AccountLimitsProbe"/> reads it.</summary>
    public const string SnapshotFile = "boosterai-limits.json";

    /// <summary>Written beside tab-lib.sh in each session directory (TabSession).</summary>
    public const string ScriptFile = "statusline.py";

    /// <summary>The <c>statusLine.command</c> for a session directory (a Linux path); the directory is single-quoted for the shell.</summary>
    public static string Command(string sessionDir) => "python3 '" + sessionDir.Replace("'", "'\\''") + "/" + ScriptFile + "'";

    public const string Script = """
# BoosterAI status line (#199): saves the plan limits from Claude's status line input, then runs the user's own status line.
import json, os, subprocess, sys, time
raw = sys.stdin.buffer.read(1048577)
try: data = json.loads(raw) if len(raw) <= 1048576 else None
except Exception: data = None
if not isinstance(data, dict): data = {}
home = os.environ.get('CLAUDE_CONFIG_DIR') or os.path.expanduser('~/.claude')
def num(v):
    return v if isinstance(v, (int, float)) and not isinstance(v, bool) else None
def save():
    limits = data.get('rate_limits')
    if not isinstance(limits, dict) or not os.path.isdir(home): return
    snap = {}
    for key in ('five_hour', 'seven_day'):
        w = limits.get(key)
        if isinstance(w, dict) and num(w.get('used_percentage')) is not None:
            snap[key] = {'used_percentage': w['used_percentage'], 'resets_at': num(w.get('resets_at'))}
    # #294: a spend cap (Claude sends it on a gateway sign-in): its share and, for a USD cap, the amounts; nothing else.
    w = limits.get('spend_limit')
    if isinstance(w, dict) and num(w.get('used_percentage')) is not None:
        snap['spend_limit'] = {k: w[k] for k in ('used_percentage', 'resets_at', 'used_usd', 'limit_usd') if num(w.get(k)) is not None}
        if isinstance(w.get('period'), str): snap['spend_limit']['period'] = w['period'][:20]
    if not snap: return
    path = os.path.join(home, 'boosterai-limits.json')
    # Wall clock on purpose (#280): captured_at and resets_at are read by BoosterAI and later status line runs.
    now = int(time.time())
    try:
        with open(path, 'rb') as f: old = json.loads(f.read(65536))
        if {k: v for k, v in old.items() if k != 'captured_at'} == snap and 0 <= now - old.get('captured_at', 0) < 30: return
    except Exception: pass
    snap['captured_at'] = now
    tmp = '%s.%d.tmp' % (path, os.getpid())
    try:
        with open(tmp, 'w') as f: json.dump(snap, f)
        os.replace(tmp, path)
    finally:
        if os.path.exists(tmp): os.remove(tmp)
def own():
    workspace = data.get('workspace') if isinstance(data.get('workspace'), dict) else {}
    project = workspace.get('project_dir') or data.get('cwd') or os.getcwd()
    files = [os.path.join(home, 'settings.json')]
    if isinstance(project, str): files = [os.path.join(project, '.claude', n) for n in ('settings.local.json', 'settings.json')] + files
    for path in files:
        try:
            with open(path, 'rb') as f: settings = json.loads(f.read(1048576))
        except Exception: continue
        if not isinstance(settings, dict) or 'statusLine' not in settings: continue
        line = settings['statusLine']
        if isinstance(line, dict) and line.get('type', 'command') == 'command' and isinstance(line.get('command'), str) and line['command'].strip():
            return line['command']
        return None
    return None
try: save()
except Exception: pass
if os.environ.get('BOOSTERAI_STATUSLINE'): sys.exit(0)
try: command = own()
except Exception: command = None
if command:
    env = dict(os.environ, BOOSTERAI_STATUSLINE='1')
    try:
        p = subprocess.Popen(['bash', '-c', command], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, env=env, start_new_session=True)
        try: out = p.communicate(raw, timeout=10)[0]
        except subprocess.TimeoutExpired:
            os.killpg(p.pid, 9)
            out = p.communicate()[0]
        sys.stdout.buffer.write(out[:65536])
    except Exception: pass
""";
}

/// <summary>
/// The status line BoosterAI gives its interactive AGY tabs (#206) through their <c>--settings</c> file. AGY passes its
/// documented status line JSON on stdin, including <c>quota</c> buckets (<c>remaining_fraction</c>, <c>reset_time</c>,
/// <c>reset_in_seconds</c>, <c>disabled</c>). The script saves only the highest used percentage of active short (≤ 24 h) and
/// weekly buckets to <c>boosterai-limits.json</c> under <c>~/.gemini/antigravity-cli</c> (no email, transcripts or credentials),
/// then chains the user's own configured <c>statusLine</c> if any; without one it prints nothing and AGY keeps its built-in
/// status line through <c>stack_with_default: true</c>.
/// </summary>
public static class AgyStatusLine
{
    /// <summary>The snapshot's file name in AGY's directory; <see cref="AccountLimitsProbe"/> reads it.</summary>
    public const string SnapshotFile = "boosterai-limits.json";

    /// <summary>Written beside tab-lib.sh in each session directory (TabSession).</summary>
    public const string ScriptFile = "agy-statusline.py";

    /// <summary>The <c>statusLine.command</c> for a session directory (a Linux path); the directory is single-quoted for the shell.</summary>
    public static string Command(string sessionDir) => "python3 '" + sessionDir.Replace("'", "'\\''") + "/" + ScriptFile + "'";

    public const string Script = """
# BoosterAI AGY status line (#206): saves quota usage from AGY's status line input, then runs the user's own status line if configured.
import datetime, json, os, subprocess, sys, time
raw = sys.stdin.buffer.read(1048577)
try: data = json.loads(raw) if len(raw) <= 1048576 else None
except Exception: data = None
if not isinstance(data, dict): data = {}
home = os.environ.get('BOOSTERAI_AGY_HOME') or os.path.expanduser('~/.gemini/antigravity-cli')
def num(v):
    return v if isinstance(v, (int, float)) and not isinstance(v, bool) else None
def parse_reset(bucket, now):
    rt = bucket.get('reset_time')
    if isinstance(rt, str) and rt.strip():
        try:
            dt = datetime.datetime.fromisoformat(rt.strip().replace('Z', '+00:00'))
            if dt.tzinfo is None: dt = dt.replace(tzinfo=datetime.timezone.utc)
            ts = int(dt.timestamp())
            if ts > 0: return ts
        except Exception: pass
    sec = num(bucket.get('reset_in_seconds'))
    if sec is not None and sec > 0: return int(now + sec)
    return None
def save():
    quota = data.get('quota')
    if not isinstance(quota, dict) or not os.path.isdir(home): return
    # Wall clock on purpose (#280): captured_at and resets_at are read by BoosterAI and later status line runs.
    now = int(time.time())
    snap = {}
    for bid, b in quota.items():
        if not isinstance(bid, str) or not isinstance(b, dict) or b.get('disabled') is True: continue
        rem = num(b.get('remaining_fraction'))
        if rem is None or rem < 0 or rem > 1: continue
        resets_at = parse_reset(b, now)
        used = round(max(0.0, min(100.0, (1.0 - rem) * 100.0)), 2)
        low = bid.lower()
        rsec = num(b.get('reset_in_seconds'))
        named_short = any(k in low for k in ('5h', 'hour', 'session'))
        named_week = 'week' in low or '7d' in low
        if resets_at is None and not (named_short or named_week): continue
        is_week = named_week or (not named_short and ((rsec is not None and rsec > 86400) or (resets_at is not None and resets_at - now > 86400)))
        key = 'seven_day' if is_week else 'five_hour'
        prev = snap.get(key)
        earlier = resets_at is not None and prev is not None and (prev['resets_at'] is None or resets_at < prev['resets_at'])
        if prev is None or used > prev['used_percentage'] or (used == prev['used_percentage'] and earlier):
            snap[key] = {'used_percentage': used, 'resets_at': resets_at}
    if not snap: return
    path = os.path.join(home, 'boosterai-limits.json')
    try:
        with open(path, 'rb') as f: old = json.loads(f.read(65536))
        if {k: v for k, v in old.items() if k != 'captured_at'} == snap and 0 <= now - old.get('captured_at', 0) < 30: return
    except Exception: pass
    snap['captured_at'] = now
    tmp = '%s.%d.tmp' % (path, os.getpid())
    try:
        with open(tmp, 'w') as f: json.dump(snap, f)
        os.replace(tmp, path)
    finally:
        if os.path.exists(tmp): os.remove(tmp)
def own():
    path = os.path.join(home, 'settings.json')
    try:
        with open(path, 'rb') as f: settings = json.loads(f.read(1048576))
    except Exception: return None
    if not isinstance(settings, dict) or 'statusLine' not in settings: return None
    line = settings['statusLine']
    if isinstance(line, dict) and line.get('enabled', True) is not False and line.get('type', 'command') == 'command' and isinstance(line.get('command'), str) and line['command'].strip():
        cmd = line['command'].strip()
        return os.path.expanduser(cmd) if cmd.startswith('~') else cmd
    return None
try: save()
except Exception: pass
if os.environ.get('BOOSTERAI_STATUSLINE'): sys.exit(0)
try: command = own()
except Exception: command = None
if command:
    env = dict(os.environ, BOOSTERAI_STATUSLINE='1')
    try:
        p = subprocess.Popen(['sh', '-c', command], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL, env=env, start_new_session=True)
        try: out = p.communicate(raw, timeout=4.5)[0]
        except subprocess.TimeoutExpired:
            os.killpg(p.pid, 9)
            out = p.communicate()[0]
        sys.stdout.buffer.write(out[:65536])
    except Exception: pass
""";
}
