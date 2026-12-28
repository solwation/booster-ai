using System.Collections.ObjectModel;
using Avalonia.Threading;

namespace BoosterAI;

/// <summary>The result of the last reset redemption on an account's row (#274).</summary>
public sealed record ResetMessage(string Text, bool Failed);

/// <summary>One account on an agent's Accounts page in Settings (#186); the first row is the implicit default account.</summary>
public sealed class AccountRow : Observable
{
    private readonly AgentAccountsViewModel _owner;
    internal AgentAccount? Account { get; }
    private string _name;

    internal AccountRow(AgentAccountsViewModel owner, AgentAccount? account)
    {
        _owner = owner;
        Account = account;
        _name = account?.Name ?? owner.DefaultName;
    }

    /// <summary>Key of the account's login status: its directory, empty for the default account.</summary>
    internal string Key => Account?.Directory ?? "";

    public bool IsDefault => Account is null;
    public bool CanEdit => !IsDefault;
    public string Directory => Account?.Directory ?? Accounts.DefaultDirectory(_owner.Cli);
    /// <summary>The account's name; a rename keeps the id and directory, so the tabs that use it keep it.</summary>
    public string Name
    {
        get => _name;
        set
        {
            if (!Set(ref _name, value ?? "")) return;
            var trimmed = _name.Trim();
            if (trimmed.Length == 0) return;
            // The default account's name is stored apart from the accounts list (#192); naming it "Standard" gives the name back.
            if (Account is null) { _owner.RenameDefault(trimmed); return; }
            if (trimmed == Account.Name) return;
            Account.Name = trimmed;
            _owner.Changed();
        }
    }
    public string UsageText => Loc.FormatCount("account.usage", _owner.UsedBy(Account));
    public string LoginName => Loc.Format("account.login.name", _name);
    public string RemoveName => Loc.Format("account.remove.name", _name);
    /// <summary>The last known login status (#192); Unknown until a check has answered.</summary>
    public AccountLoginStatus Status => _owner.StatusOf(Key);
    public string StatusText => _owner.IsChecking(Key) && !_owner.HasStatus(Key) ? Loc.Get("account.status.checking") : Status.Text;
    /// <summary>Who is logged in, shown beside the name; empty when unknown or logged out.</summary>
    public string Identity => Status.Identity;
    public bool HasIdentity => Identity.Length > 0;
    public bool IsLoggedIn => Status.State == LoginState.LoggedIn;
    public bool IsLoggedOut => Status.State == LoginState.LoggedOut;
    /// <summary>"Logga in" until the account is logged in, then "Logga in igen".</summary>
    public string LoginText => Loc.Get(IsLoggedIn ? "account.login.again" : "account.login");
    public void Login() => _owner.Login(this);
    internal Task<ResetOutcome?> UseResetAsync(Func<string, int, Task<bool>> confirm) => _owner.UseResetAsync(this, confirm);
    public void Remove() => _owner.Remove(this);
    /// <summary>The account's last read plan limits (#199), with windows that have reset since dropped; Unknown until a read answered.</summary>
    public AccountLimits Limits => _owner.LimitsOf(Key).AsOf(_owner.Now);
    /// <summary>"5 h": the short window's length when the agent gave one, otherwise the usual five hours.</summary>
    public string SessionLabel => Loc.Format("account.limit.hours", Loc.Number((Limits.Session?.Minutes ?? 300) / 60.0, "0.#"));
    public string WeekLabel => Loc.Get("account.limit.week");
    public bool HasSession => Limits.Session is not null;
    public bool HasWeek => Limits.Week is not null;
    /// <summary>A window the agent does not have (#287) gets no row on the Accounts page; an unread one still says "Okänd".</summary>
    public bool ShowSession => !Limits.SessionAbsent;
    public bool ShowWeek => !Limits.WeekAbsent;
    /// <summary>The bar's value; a use above 100 % (Codex allows it) fills the bar.</summary>
    public double SessionPercent => Math.Clamp(Limits.Session?.UsedPercent ?? 0, 0, 100);
    public double WeekPercent => Math.Clamp(Limits.Week?.UsedPercent ?? 0, 0, 100);
    public string SessionText => LimitText.Used(Limits.Session, _owner.Now, Limits.SessionReset);
    public string WeekText => LimitText.Used(Limits.Week, _owner.Now, Limits.WeekReset);
    public string CreditsText => LimitText.Credits(Limits.Credits);
    public bool HasCredits => CreditsText.Length > 0;
    /// <summary>
    /// Claude's Fable window (#430), when a /usage read of the account answered: whichever model the tabs run. Its own row, sharing
    /// the grid row with Codex's monthly credits (never both on one account); an old read names its time.
    /// </summary>
    private (LimitWindow Window, DateTimeOffset? At)? Fable => _owner.FableOf(Key);
    public bool HasFable => Fable is not null;
    public string FableLabel => Loc.Get("account.limit.fable");
    public double FablePercent => Math.Clamp(Fable?.Window.UsedPercent ?? 0, 0, 100);
    public string FableText => Fable is { } f ? LimitText.Used(f.Window, _owner.Now)
        + (f.At is { } at && _owner.Now - at >= LimitIndicator.StaleAfter ? " · " + LimitText.Age(at, _owner.Now) : "") : "";
    /// <summary>Claude's spend limit (#294): a bar for its used share and "12,40 $ av 50,00 $ (≈ 131 kr av 527 kr, kurs 27 nov) · återställs …".</summary>
    public bool HasSpend => Limits.Spend is not null;
    public string SpendLabel => Loc.Get("account.limit.spend");
    public double SpendPercent => Math.Clamp(Limits.Spend?.UsedPercent ?? 0, 0, 100);
    public string SpendText => Limits.Spend is { } spend ? LimitText.Spend(spend, _owner.Now) : "";
    /// <summary>
    /// Codex's monthly credit limit (#297), when the app-server reports one: a bar for its used share and "1 200 av 5 000 använda ·
    /// återställs …", in credits, never money. Hidden once its reset time has passed, until the next read.
    /// </summary>
    public MonthlyCredits? Monthly => _owner.MonthlyOf(Key) is { } m && !(m.ResetsAt <= _owner.Now) ? m : null;
    public bool HasMonthly => Monthly is not null;
    public string MonthlyLabel => Loc.Get("account.limit.monthly");
    public double MonthlyPercent => Math.Clamp(Monthly?.UsedPercent ?? 0, 0, 100);
    public string MonthlyText => Monthly is { } m ? LimitText.MonthlyCredits(m, _owner.Now) : "";
    /// <summary>"avläst för 8 min sedan": when the agent reported the values; "Ingen avläsning än" before any.</summary>
    public string LimitsAge => Limits.At is { } at ? LimitText.Age(at, _owner.Now) : Loc.Get("account.limit.never");
    public string LimitsTip => Loc.Get("account.limit.tip." + _owner.Cli) + Limits.RefreshNote;

    /// <summary>Codex's earned rate-limit resets (#274); null while unknown (not read yet, another agent, or the service did not say).</summary>
    public ResetCredits? Resets => _owner.ResetsOf(Key);
    /// <summary>"2 resets kvar" beside the limits; empty while unknown, so nothing is guessed.</summary>
    public string ResetsText => Resets is { } r ? Loc.FormatCount("account.resets", r.Available) : "";
    public bool HasResets => ResetsText.Length > 0;
    /// <summary>The account's usage is used up now: Codex said so, or a known window is at 100 %.</summary>
    public bool QuotaExhausted => Resets?.Exhausted == true || Limits.Session?.UsedPercent >= 100 || Limits.Week?.UsedPercent >= 100;
    /// <summary>"Använd reset" shows only when a reset is available, the quota is used up and no redemption runs for the account.</summary>
    public bool CanUseReset => Resets is { Available: > 0 } && QuotaExhausted && !_owner.IsRedeeming(Key);
    public string UseResetName => Loc.Format("account.reset.use.name", _name);
    /// <summary>The last redemption's result on this row (#274); the error banner says the same for a failure.</summary>
    public string ResetMessage => _owner.ResetMessageOf(Key)?.Text ?? "";
    public bool HasResetMessage => ResetMessage.Length > 0;
    public bool ResetFailed => _owner.ResetMessageOf(Key)?.Failed == true;

    internal void RefreshLimits()
    {
        foreach (var name in new[] { nameof(Limits), nameof(SessionLabel), nameof(HasSession), nameof(HasWeek), nameof(ShowSession), nameof(ShowWeek), nameof(SessionPercent), nameof(WeekPercent),
            nameof(SessionText), nameof(WeekText), nameof(LimitsTip), nameof(CreditsText), nameof(HasCredits), nameof(HasFable), nameof(FablePercent), nameof(FableText), nameof(HasSpend), nameof(SpendPercent), nameof(SpendText), nameof(LimitsAge),
            nameof(Monthly), nameof(HasMonthly), nameof(MonthlyPercent), nameof(MonthlyText),
            nameof(Resets), nameof(ResetsText), nameof(HasResets), nameof(QuotaExhausted), nameof(CanUseReset),
            nameof(ResetMessage), nameof(HasResetMessage), nameof(ResetFailed) }) Raise(name);
    }

    internal void RefreshStatus()
    {
        foreach (var name in new[] { nameof(Status), nameof(StatusText), nameof(Identity), nameof(HasIdentity), nameof(IsLoggedIn), nameof(IsLoggedOut), nameof(LoginText) }) Raise(name);
    }

    internal void Refresh()
    {
        Raise(nameof(UsageText));
        Raise(nameof(LoginName));
        Raise(nameof(RemoveName));
        Raise(nameof(UseResetName));
    }
}

/// <summary>
/// An agent's accounts in Settings (#186): add, rename, remove and log in. Only agents with a configuration directory
/// variable (<see cref="Accounts.Supports"/>) get one; the others only have their default account.
/// </summary>
public sealed class AgentAccountsViewModel : Observable
{
    private readonly MainViewModel _owner;
    private string _newName = "";
    public string Cli { get; }

    internal AgentAccountsViewModel(MainViewModel owner, string cli)
    {
        _owner = owner;
        Cli = cli;
        Reload();
    }

    public ObservableCollection<AccountRow> Rows { get; } = [];
    public string EnvVar => Accounts.EnvVar(Cli) ?? "";
    internal string DefaultName => _owner.DefaultAccountName(Cli);
    internal void RenameDefault(string name) { if (_owner.SetDefaultAccountName(Cli, name)) _owner.AccountsEdited(Cli); }

    private readonly Dictionary<string, AccountLoginStatus> _status = [];
    private readonly HashSet<string> _checking = [];
    // The app updates these on the UI thread; a check's continuation may run on another thread (tests), so access is locked.
    private readonly object _statusLock = new();
    internal AccountLoginStatus StatusOf(string key) { lock (_statusLock) return _status.GetValueOrDefault(key) ?? AccountLoginStatus.Unknown; }
    internal bool HasStatus(string key) { lock (_statusLock) return _status.ContainsKey(key); }
    internal bool IsChecking(string key) { lock (_statusLock) return _checking.Contains(key); }

    private DateTimeOffset? _lastStatusRefresh;

    /// <summary>
    /// Checks every account's login in the background (#192). Only window activation reuses a recent check (#693).
    /// Entering Accounts always refreshes, and a completed login has its own immediate RecheckAsync (#306).
    /// An account that is already being checked is skipped, so a trigger during a check never starts a second one. The returned
    /// task completes when the started checks have answered; the UI never waits for it.
    /// </summary>
    internal Task RefreshStatusAsync(bool onActivation = false)
    {
        var now = Now;
        if (onActivation && _lastStatusRefresh is { } last && now >= last && now - last < MainViewModel.LimitsRefreshInterval)
            return Task.CompletedTask;
        if (_owner.AccountStatusEnabled) _lastStatusRefresh = now;
        var limits = RefreshLimitsAsync();
        if (!_owner.AccountStatusEnabled) return limits;
        var started = new List<Task> { limits };
        foreach (var row in Rows.ToList())
        {
            bool start;
            lock (_statusLock) start = _checking.Add(row.Key);
            if (start) started.Add(CheckAsync(row.Account, row.Key));
        }
        if (started.Count > 0) foreach (var row in Rows) row.RefreshStatus();
        return Task.WhenAll(started);
    }

    private readonly Dictionary<string, AccountLimits> _limits = [];
    private int _quotaGeneration;

    internal void ResetQuotaForDistro()
    {
        _lastStatusRefresh = null;
        lock (_statusLock)
        {
            _quotaGeneration++;
            _limits.Clear(); _reading.Clear(); _resets.Clear(); _monthly.Clear();
            _resetsReadAt.Clear(); _resetReadFailures.Clear(); _resetsBusy.Clear(); _resetMessages.Clear();
        }
        foreach (var row in Rows) row.RefreshLimits();
    }
    private readonly HashSet<string> _reading = [];
    internal AccountLimits LimitsOf(string key) { lock (_statusLock) return _limits.GetValueOrDefault(key) ?? AccountLimits.Unknown; }

    /// <summary>Claude's Fable window of the account (#430) from the last /usage read, with when it was read; null for other agents.</summary>
    internal (LimitWindow Window, DateTimeOffset? At)? FableOf(string key) => Cli == "claude" ? _owner.FableOf(key) : null;
    internal bool HasLimits(string key) { lock (_statusLock) return _limits.ContainsKey(key); }
    internal DateTimeOffset Now => _owner.LimitsClock();

    /// <summary>
    /// Reads every account's plan limits in the background (#199), with the login checks: when the Accounts page shows and the
    /// window is activated. An account already being read is skipped.
    /// </summary>
    internal Task RefreshLimitsAsync(IReadOnlySet<string>? onlyAccounts = null)
    {
        if (!_owner.AccountLimitsEnabled) return Task.CompletedTask;
        var started = new List<Task>();
        // #493: all accounts in one read (joining the main refresh's batch when it started this).
        _ = _owner.BatchLimitReads(() =>
        {
            foreach (var row in Rows.ToList())
            {
                if (onlyAccounts is not null && !onlyAccounts.Contains(row.Key)) continue;
                bool start;
                lock (_statusLock) start = _reading.Add(row.Key);
                if (start) started.Add(ReadLimitsAsync(row.Account, row.Key));
            }
            return Task.CompletedTask;
        });
        if (Cli == "codex") started.Add(RefreshResetsAsync(onlyAccounts: onlyAccounts));
        return Task.WhenAll(started);
    }

    private readonly Dictionary<string, ResetCredits?> _resets = [];
    private readonly Dictionary<string, MonthlyCredits?> _monthly = [];
    private readonly Dictionary<string, DateTimeOffset> _resetsReadAt = [];
    private readonly Dictionary<string, int> _resetReadFailures = [];
    private readonly HashSet<string> _resetsBusy = [];
    private readonly HashSet<string> _redeeming = [];
    private readonly Dictionary<string, ResetMessage> _resetMessages = [];
    internal ResetCredits? ResetsOf(string key) { lock (_statusLock) return _resets.GetValueOrDefault(key); }
    /// <summary>The account's monthly credit limit (#297) from the same app-server read; null while unknown or when the plan has none.</summary>
    internal MonthlyCredits? MonthlyOf(string key) { lock (_statusLock) return _monthly.GetValueOrDefault(key); }
    internal bool IsRedeeming(string key) { lock (_statusLock) return _redeeming.Contains(key); }
    internal ResetMessage? ResetMessageOf(string key) { lock (_statusLock) return _resetMessages.GetValueOrDefault(key); }

    /// <summary>
    /// Reads Codex's reset count of every account (#274) at most every <see cref="CodexResets.Interval"/>, since each read starts an
    /// app-server; <paramref name="force"/> (after a redemption) reads at once. Never while a redemption for the account runs.
    /// </summary>
    internal Task RefreshResetsAsync(bool force = false, IReadOnlySet<string>? onlyAccounts = null)
    {
        if (Cli != "codex" || !_owner.AccountLimitsEnabled || !_owner.CodexResetsEnabled) return Task.CompletedTask;
        var now = Now;
        var started = new List<Task>();
        foreach (var row in Rows.ToList())
        {
            if (onlyAccounts is not null && !onlyAccounts.Contains(row.Key)) continue;
            bool start;
            lock (_statusLock)
            {
                start = !_resetsBusy.Contains(row.Key) && !_redeeming.Contains(row.Key)
                    && (force || !_resetsReadAt.TryGetValue(row.Key, out var at) || now - at >= QuotaRefresh.RetryInterval(_resetReadFailures.GetValueOrDefault(row.Key))
                        || QuotaRefresh.CrossedReset(LimitsOf(row.Key), at, now));
                if (start) { _resetsBusy.Add(row.Key); _resetsReadAt[row.Key] = now; }
            }
            if (start) started.Add(ReadResetsAsync(row.Account, row.Key));
        }
        return Task.WhenAll(started);
    }

    private async Task ReadResetsAsync(AgentAccount? account, string key)
    {
        var distro = _owner.QuotaDistro;
        var started = Now;
        var generation = _quotaGeneration;
        CodexAppRead result;
        try { result = await _owner.ReadCodexResetsAsync(account?.Directory) ?? CodexAppRead.None; }
        catch (Exception e) when (e is not OutOfMemoryException) { result = CodexAppRead.None; }
        if (distro != _owner.QuotaDistro || generation != _quotaGeneration) return;
        var keep = key == "" || Rows.Any(r => r.Key == key);
        lock (_statusLock)
        {
            _resetsBusy.Remove(key);
            if (keep)
            {
                _resets[key] = result.Resets; _monthly[key] = result.Monthly;
                _resetReadFailures[key] = result.QuotaLimits is not null || result.Resets is not null || result.Monthly is not null
                    ? 0 : QuotaRefresh.CountFailure(_resetReadFailures.GetValueOrDefault(key), result.Status);
                var fresh = result.QuotaLimits;
                var hasQuota = fresh is not null && (fresh.Session is not null || fresh.Week is not null || fresh.Credits is not null);
                StoreLimits(key, hasQuota ? fresh! with { At = started, RefreshStatus = QuotaReadStatus.Current }
                    : AccountLimits.Unknown with { RefreshStatus = result.Status == QuotaReadStatus.Current && result.Monthly is null ? QuotaReadStatus.Unavailable : result.Status });
            }
        }
        foreach (var row in Rows) row.RefreshLimits();
        _owner.ResetsChanged(Cli);
        _owner.AccountLimitsChanged(Cli);
        if (keep && result.QuotaLimits is { } limits)
            _owner.ObserveQuotaLifecycle(distro, Cli, key, limits with { At = started }, result.UsageBlocked);
    }

    /// <summary>
    /// "Använd reset" (#274): asks <paramref name="confirm"/> ("Kontot har N resets kvar. Vill du använda en nu?") and, on yes, redeems
    /// exactly one with a new idempotency key. No changes nothing. Success reads the count and limits again and says in the status
    /// line that a stopped Codex tab continues when the user types <c>continue</c> in it; BoosterAI cannot tell which Codex tab
    /// stopped or whether it is idle, so it never types into one. A failure shows on the row and in the error banner, whose
    /// "Försök igen" retries the same attempt (same key, so never a second reset). Returns the outcome; null when nothing was sent.
    /// </summary>
    internal async Task<ResetOutcome?> UseResetAsync(AccountRow row, Func<string, int, Task<bool>> confirm)
    {
        if (!row.CanUseReset || row.Resets is not { } resets) return null;
        if (!await confirm(row.Name, resets.Available)) return null;
        return await RedeemAsync(row.Account, row.Key, row.Name, Guid.NewGuid());
    }

    private async Task<ResetOutcome?> RedeemAsync(AgentAccount? account, string key, string name, Guid attempt)
    {
        lock (_statusLock)
        {
            if (!_redeeming.Add(key)) return null;
            _resetMessages.Remove(key);
        }
        foreach (var r in Rows) r.RefreshLimits();
        _owner.ResetsChanged(Cli); // the status popup's "Använd reset" (#293) hides while the redemption runs
        ResetOutcome outcome;
        try { outcome = await _owner.ConsumeCodexResetAsync(account?.Directory, attempt); }
        catch (Exception e) when (e is not OutOfMemoryException) { outcome = ResetOutcome.Failed; }
        var ok = CodexResets.Succeeded(outcome);
        var text = Loc.Format(outcome switch
        {
            ResetOutcome.Reset or ResetOutcome.AlreadyRedeemed => "account.reset.done",
            ResetOutcome.NothingToReset => "account.reset.nothing",
            ResetOutcome.NoCredit => "account.reset.noCredit",
            _ => "account.reset.failed",
        }, name);
        lock (_statusLock)
        {
            _redeeming.Remove(key);
            _resetMessages[key] = new ResetMessage(text, !ok);
            if (ok) _resetsReadAt.Remove(key);
        }
        foreach (var r in Rows) r.RefreshLimits();
        _owner.ResetsChanged(Cli);
        _owner.ResetRedeemed(Cli, outcome, text, () => _ = RedeemAsync(account, key, name, attempt));
        if (ok) await Task.WhenAll(RefreshResetsAsync(force: true), RefreshLimitsAsync());
        return outcome;
    }

    /// <summary>Screenshots (--fake-limits): invented reset counts beside the invented limits; the maxed account can use one.</summary>
    private void ShowSampleResets()
    {
        if (Cli != "codex") return;
        lock (_statusLock)
            for (var i = 0; i < Rows.Count; i++)
                _resets[Rows[i].Key] = (i % 6) switch { 0 => new ResetCredits(2, false), 4 => new ResetCredits(1, true), 3 => new ResetCredits(0, false), _ => null };
    }

    /// <summary>A /usage read started for Claude's credits (#428) answered: applies them to the stored reading and checks it again.</summary>
    private void CreditsArrived(AgentAccount? account, string key, string distro)
    {
        if (distro != _owner.QuotaDistro) return;
        AccountLimits merged;
        lock (_statusLock)
        {
            if (!_limits.TryGetValue(key, out var stored)) return;
            merged = _owner.WithClaudeCredits(account?.Directory, stored, () => { });
            if (merged == stored) return;
            _limits[key] = merged;
        }
        Dispatcher.UIThread.Post(() => { foreach (var row in Rows) row.RefreshLimits(); });
        _owner.AccountLimitsChanged(Cli);
        _owner.CheckQuota(Cli, key, Rows.Count > 1 ? account?.Name ?? DefaultName : null, merged, distro);
    }

    /// <summary>A late disk snapshot cannot replace a newer status read, and a failed refresh keeps its last known values.</summary>
    private void StoreLimits(string key, AccountLimits incoming)
    {
        var previous = _limits.GetValueOrDefault(key) ?? AccountLimits.Unknown;
        if (incoming.At is null || previous.At > incoming.At)
        {
            _limits[key] = incoming.RefreshStatus == QuotaReadStatus.Unchecked ? previous
                : previous with { RefreshStatus = incoming.RefreshStatus };
            return;
        }
        _limits[key] = AfterSnapshot(previous, incoming);
    }

    /// <summary>
    /// #782: the same saved snapshot read again from disk says nothing about the last status read, so why that failed stays known.
    /// </summary>
    internal static AccountLimits AfterSnapshot(AccountLimits previous, AccountLimits incoming) =>
        incoming.RefreshStatus == QuotaReadStatus.Unchecked && previous.At == incoming.At
            ? incoming with { RefreshStatus = previous.RefreshStatus } : incoming;

    internal void ApplyUsageReport(string key, ClaudeUsageReport? report, QuotaReadStatus status)
    {
        lock (_statusLock)
        {
            if (key != "" && !Rows.Any(r => r.Key == key)) return;
            var previous = _limits.GetValueOrDefault(key) ?? AccountLimits.Unknown;
            if (report is { Session: null, Week: null })
                _limits[key] = previous with { Fable = report.Fable, Credits = report.Credits ?? previous.Credits, RefreshStatus = status };
            else StoreLimits(key, report is null ? AccountLimits.Unknown with { RefreshStatus = status }
                : new AccountLimits(report.Session, report.Week, report.Credits, report.At)
                    { Fable = report.Fable, Spend = previous.Spend, RefreshStatus = status });
        }
    }

    private async Task ReadLimitsAsync(AgentAccount? account, string key)
    {
        var distro = _owner.QuotaDistro;
        var generation = _quotaGeneration;
        AccountLimits result;
        try { result = await _owner.ReadAccountLimitsAsync(Cli, account?.Directory); }
        catch (Exception e) when (e is not OutOfMemoryException) { result = AccountLimits.Unknown; }
        if (distro != _owner.QuotaDistro || generation != _quotaGeneration) return;
        if (Cli == "claude") result = _owner.WithClaudeCredits(account?.Directory, result, () => CreditsArrived(account, key, distro));
        var keep = key == "" || Rows.Any(r => r.Key == key);
        lock (_statusLock)
        {
            _reading.Remove(key);
            if (keep) StoreLimits(key, result);
        }
        foreach (var row in Rows) row.RefreshLimits();
        _owner.AccountLimitsChanged(Cli);
        if (keep) _owner.CheckQuota(Cli, key, Rows.Count > 1 ? account?.Name ?? DefaultName : null, result, distro);
    }

    /// <summary>
    /// Screenshots (--fake-limits): invented limits in row order (both windows, Unknown, only the week, near the limit, maxed
    /// yesterday, reset since); never reads a file.
    /// </summary>
    internal void ShowSampleLimits(string cli)
    {
        var now = Now;
        var hour = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, now.Offset);
        AccountLimits[] cycle =
        [
            new(new LimitWindow(37, hour.AddHours(3).AddMinutes(20), 300), new LimitWindow(62, hour.AddDays(3).AddHours(2), 10080),
                cli == "codex" ? new LimitCredits(true, false, "120") : null, hour.AddMinutes(-15))
                { Fable = cli == "claude" ? new LimitWindow(82.5, hour.AddDays(3).AddHours(2)) : null },
            AccountLimits.Unknown,
            // Codex plans may report only the week: then there is no 5 h window at all (#231), which is not Unknown.
            new(null, new LimitWindow(8, hour.AddDays(5), 10080), cli == "codex" ? new LimitCredits(false, false, null) : null, hour.AddDays(-1).AddHours(2)) { SessionAbsent = cli == "codex" },
            new(new LimitWindow(91, hour.AddHours(1).AddMinutes(40), 300), new LimitWindow(64, hour.AddDays(2), 10080), null, hour.AddMinutes(-4)),
            // #214: an account no tab uses, maxed at its last reading yesterday, and one whose windows have reset since.
            new(new LimitWindow(100, hour.AddHours(-20), 300), new LimitWindow(100, hour.AddDays(1).AddHours(3), 10080), null, hour.AddDays(-1).AddHours(-2)),
            new(new LimitWindow(97, hour.AddHours(-2), 300), new LimitWindow(70, hour.AddHours(-1), 10080), null, hour.AddDays(-2)),
        ];
        lock (_statusLock) for (var i = 0; i < Rows.Count; i++) _limits[Rows[i].Key] = cycle[i % cycle.Length];
        ShowSampleResets();
        foreach (var row in Rows) row.RefreshLimits();
        _owner.AccountLimitsChanged(Cli);
    }

    /// <summary>Screenshots (--fake-limit-change): a new reading for the first account, through the same path as a real one.</summary>
    internal void SetSampleLimits(string cli, AccountLimits limits)
    {
        if (Rows.Count == 0) return;
        lock (_statusLock) _limits[Rows[0].Key] = limits;
        foreach (var row in Rows) row.RefreshLimits();
        _owner.AccountLimitsChanged(Cli);
    }

    /// <summary>Screenshots (--fake-credits, #293): an invented reset count for the first account.</summary>
    internal void SetSampleResets(ResetCredits? resets)
    {
        if (Rows.Count == 0) return;
        lock (_statusLock) _resets[Rows[0].Key] = resets;
        foreach (var row in Rows) row.RefreshLimits();
        _owner.ResetsChanged(Cli);
    }

    /// <summary>Screenshots (--fake-balance, #297): an invented monthly credit limit for the first account.</summary>
    internal void SetSampleMonthly(MonthlyCredits? monthly)
    {
        if (Rows.Count == 0) return;
        lock (_statusLock) _monthly[Rows[0].Key] = monthly;
        foreach (var row in Rows) row.RefreshLimits();
        _owner.ResetsChanged(Cli);
    }

    /// <summary>Screenshots: invented statuses, in row order (logged in, logged out, unknown, then again); never runs an agent.</summary>
    internal void ShowSampleStatus(string cli)
    {
        var sample = cli == "codex" ? new AccountLoginStatus(LoginState.LoggedIn, null, "ChatGPT") : new AccountLoginStatus(LoginState.LoggedIn, "namn@example.com · Example AB");
        AccountLoginStatus[] cycle = [sample, AccountLoginStatus.LoggedOut, AccountLoginStatus.Unknown];
        lock (_statusLock) for (var i = 0; i < Rows.Count; i++) _status[Rows[i].Key] = cycle[i % cycle.Length];
        foreach (var row in Rows) row.RefreshStatus();
    }

    /// <summary>A check that starts at once, also while another is running (#306: a login just finished); returns the answer.</summary>
    internal Task<AccountLoginStatus> RecheckAsync(AgentAccount? account)
    {
        var key = account?.Directory ?? "";
        lock (_statusLock) _checking.Add(key);
        return CheckAsync(account, key);
    }

    private async Task<AccountLoginStatus> CheckAsync(AgentAccount? account, string key)
    {
        AccountLoginStatus result;
        try { result = await _owner.CheckAccountLoginAsync(Cli, account?.Directory); }
        catch (Exception e) when (e is not OutOfMemoryException) { result = AccountLoginStatus.Unknown; }
        // An account removed meanwhile keeps no status.
        var keep = key == "" || Rows.Any(r => r.Key == key);
        lock (_statusLock)
        {
            _checking.Remove(key);
            if (keep) _status[key] = result;
        }
        foreach (var row in Rows) row.RefreshStatus();
        _owner.AccountStatusChanged(Cli);
        return result;
    }
    public string Explanation => Loc.Format("account.explanation", Loc.Display("llm", Cli), EnvVar, Accounts.DefaultDirectory(Cli));
    /// <summary>The overview card's line: how many accounts the agent has, the default one included.</summary>
    public string Summary => Loc.FormatCount("account.count", Rows.Count);

    public string NewName
    {
        get => _newName;
        set { if (Set(ref _newName, value ?? "")) Raise(nameof(CanAdd)); }
    }
    public bool CanAdd => _newName.Trim().Length > 0;

    internal void Reload()
    {
        _lastStatusRefresh = null;
        Rows.Clear();
        Rows.Add(new AccountRow(this, null));
        foreach (var account in _owner.AccountsFor(Cli)) Rows.Add(new AccountRow(this, account));
        Raise(nameof(Summary));
    }

    internal int UsedBy(AgentAccount? account) => _owner.TabsUsingAccount(Cli, account?.Id ?? "");

    /// <summary>Adds an account named <see cref="NewName"/> with its own directory; true when added.</summary>
    public bool Add()
    {
        if (!CanAdd) return false;
        var account = _owner.AddAccount(Cli, _newName);
        _lastStatusRefresh = null;
        Rows.Add(new AccountRow(this, account));
        NewName = "";
        Raise(nameof(Summary));
        return true;
    }

    /// <summary>Removes the account from BoosterAI; its directory and login stay on disk. Tabs that used it use the default account.</summary>
    public void Remove(AccountRow row)
    {
        if (row.Account is not { } account) return;
        _owner.RemoveAccount(account);
        Rows.Remove(row);
        lock (_statusLock) { _status.Remove(row.Key); _limits.Remove(row.Key); _resets.Remove(row.Key); _resetsReadAt.Remove(row.Key); _resetMessages.Remove(row.Key); }
        Raise(nameof(Summary));
        RefreshUsage();
    }

    public void Login(AccountRow row)
    {
        if (row.Account is { } account) _owner.LoginAccount(account);
        else _owner.LoginDefaultAccount(Cli, row.Name);
    }

    internal void Changed() => _owner.AccountsEdited(Cli);

    internal void RefreshUsage()
    {
        foreach (var row in Rows) row.Refresh();
    }
}

public sealed partial class MainViewModel
{
    private readonly Dictionary<string, AgentAccountsViewModel> _accountEditors = [];

    /// <summary>The Accounts page of an agent in Settings; null for an agent without separate accounts.</summary>
    internal AgentAccountsViewModel? AccountsEditor(string cli)
    {
        if (!Accounts.Supports(cli)) return null;
        if (!_accountEditors.TryGetValue(cli, out var editor)) _accountEditors[cli] = editor = new AgentAccountsViewModel(this, cli);
        return editor;
    }

    /// <summary>Off until the real app starts its background checks; tests and screenshots never run an agent.</summary>
    internal bool AccountStatusEnabled { get; set; }
    internal Func<string, string, string?, Task<AccountLoginStatus>> CheckAccountLogin { get; set; } =
        (distro, llm, directory) => Task.Run(() => AccountStatusProbe.Check(distro, llm, directory));
    internal Task<AccountLoginStatus> CheckAccountLoginAsync(string llm, string? directory) =>
        directory is not null && !Accounts.IsValidDirectory(directory) ? Task.FromResult(AccountLoginStatus.Unknown) : CheckAccountLogin(_cfg.WslDistro, llm, directory);

    /// <summary>Off until the real app starts its background checks (#199); tests and screenshots never read an account's files.</summary>
    internal bool AccountLimitsEnabled { get; set; }
    internal Func<DateTimeOffset> LimitsClock { get; set; } = () => DateTimeOffset.Now;

    /// <summary>The animated plan-limit changes (#234); memory only until the real app starts (see <see cref="StartSetupChecks"/>).</summary>
    internal LimitAnimations LimitAnim { get; set; } = new();
    private DispatcherTimer? _limitAnimTimer;

    /// <summary>
    /// The usage history per agent and account (#349); memory only until the real app starts (see <see cref="StartSetupChecks"/>),
    /// so tests and screenshots never write it.
    /// </summary>
    internal UsageHistory UsageHistory { get; set; } = new();

    /// <summary>
    /// Records each account's current reading in <see cref="UsageHistory"/> (#349), with Claude's Fable quota when known. Only the real
    /// app's readings are recorded; the history skips a reading it already has (the same report time).
    /// </summary>
    private void RecordUsage(string cli, IEnumerable<string> keys)
    {
        if (!AccountLimitsEnabled) return;
        var now = LimitsClock();
        foreach (var key in keys)
        {
            var limits = Accounts.Supports(cli) && AccountsEditor(cli) is { } editor ? SelectedLimits(editor, cli, key, includeFable: cli == "claude") : AgentLimitsOf(cli);
            UsageHistory.Record(cli, key, limits, now, MonthlyCreditsOf(cli, key));
        }
    }

    /// <summary>A tab with an agent that reports limits started or restarted (#349): a line in its account's usage chart.</summary>
    internal void MarkUsageStart(string cli, string? key)
    {
        if (AccountLimitsProbe.Supports(cli) && key is not null) UsageHistory.MarkStart(cli, key, LimitsClock());
    }

    /// <summary>
    /// The usage chart of an agent and account (#349); null without enough history. The popup fits the range to the data; the detail
    /// view (#350) passes <paramref name="span"/> for a fixed range ending now.
    /// </summary>
    internal UsageChartData? UsageChartOf(string cli, string key, bool includeFable, TimeSpan? span = null)
    {
        if (!AccountLimitsProbe.Supports(cli)) return null;
        var now = LimitsClock();
        return UsageChartModel.Build(UsageHistory.Series(cli, key), now, includeFable && cli == "claude",
            SessionLabelOf(cli, key), span is { } fixedSpan ? now - fixedSpan : null);
    }

    /// <summary>The account's short window as its rows name it ("5 h"), from the window's length when the agent reports it.</summary>
    internal string SessionLabelOf(string cli, string key)
    {
        var minutes = (Accounts.Supports(cli) && AccountsEditor(cli) is { } editor ? editor.LimitsOf(key) : AgentLimitsOf(cli)).Session?.Minutes ?? 300;
        return Loc.Format("account.limit.hours", Loc.Number(minutes / 60.0, "0.#"));
    }

    internal static string LimitAnimKey(string cli, string key, bool fable, string part) => $"{cli}|{key}|{(fable ? 1 : 0)}|{part}";

    /// <summary>The window came back or the app started: a reading that changes a level now is animated (#234).</summary>
    internal void ArmLimitAnimations() => LimitAnim.Arm(LimitsClock());

    /// <summary>
    /// Feeds a reading's levels to <see cref="LimitAnim"/> (#234): the status column's used share ("u", #369) and each window's meter
    /// ("s", "w"), per account and with or without the Fable window. Runs before the Agent boxes refresh, so they already see the change.
    /// </summary>
    private void ObserveLimitLevels(string cli, IEnumerable<string> keys)
    {
        var now = LimitsClock();
        var started = false;
        foreach (var key in keys)
            foreach (var fable in cli == "claude" ? new[] { false, true } : [false])
            {
                var indicator = LimitIndicatorOf(cli, key, fable);
                double? Meter(int i) => indicator is { } l && l.Rows.Count > i && l.Rows[i].Known ? LimitMeter.From(l.Rows[i]).Percent : null;
                started |= LimitAnim.Observe(LimitAnimKey(cli, key, fable, "u"), indicator?.UsedPercent, now);
                started |= LimitAnim.Observe(LimitAnimKey(cli, key, fable, "s"), Meter(0), now);
                started |= LimitAnim.Observe(LimitAnimKey(cli, key, fable, "w"), Meter(1), now);
            }
        if (started) Dispatcher.UIThread.Post(StartLimitAnimationFrames);
    }

    private void StartLimitAnimationFramesForScreenshot() { foreach (var tab in Tabs.ToList()) tab.RaiseLimitAnimation(); Dispatcher.UIThread.RunJobs(); }

    private void StartLimitAnimationFrames()
    {
        if (_limitAnimTimer is not null) return;
        _limitAnimTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(40) };
        _limitAnimTimer.Tick += (_, _) =>
        {
            foreach (var tab in Tabs.ToList()) tab.RaiseLimitAnimation();
            if (LimitAnim.AnyActive(LimitsClock())) return;
            _limitAnimTimer?.Stop();
            _limitAnimTimer = null;
        };
        _limitAnimTimer.Start();
    }
    private static readonly Func<string, string, string?, Task<AccountLimits>> DefaultReadAccountLimits =
        (distro, llm, directory) => Task.Run(() => AccountLimitsProbe.Read(distro, llm, directory));

    /// <summary>
    /// Reads one account's limits; tests replace it. A refresh reads its accounts through <see cref="ReadAllAccountLimits"/>, which
    /// falls back to this, once per account, while a test has replaced it.
    /// </summary>
    internal Func<string, string, string?, Task<AccountLimits>> ReadAccountLimits { get; set; } = DefaultReadAccountLimits;

    /// <summary>
    /// Reads every account of one refresh with at most one process (#493): the answers in request order. Null (the default) reads
    /// them all in one <see cref="AccountLimitsProbe.ReadMany"/>, or through a replaced <see cref="ReadAccountLimits"/>.
    /// </summary>
    internal Func<string, IReadOnlyList<AccountLimitsProbe.Request>, Task<IReadOnlyList<AccountLimits>>>? ReadAllAccountLimits { get; set; }

    private Task<IReadOnlyList<AccountLimits>> ReadAllAccountLimitsAsync(IReadOnlyList<AccountLimitsProbe.Request> requests)
    {
        var distro = _cfg.WslDistro;
        if (ReadAllAccountLimits is { } all) return all(distro, requests);
        if (ReferenceEquals(ReadAccountLimits, DefaultReadAccountLimits))
            return Task.Run(() => AccountLimitsProbe.ReadMany(distro, requests));
        return FanOut(ReadAccountLimits, distro, requests);
    }

    private static async Task<IReadOnlyList<AccountLimits>> FanOut(Func<string, string, string?, Task<AccountLimits>> one, string distro,
        IReadOnlyList<AccountLimitsProbe.Request> requests) => await Task.WhenAll(requests.Select(r => ReadOneSafely(one, distro, r)));

    /// <summary>One account of a fanned-out batch: its failure is Unknown for that account only, as an unbatched read's is.</summary>
    private static async Task<AccountLimits> ReadOneSafely(Func<string, string, string?, Task<AccountLimits>> one, string distro, AccountLimitsProbe.Request r)
    {
        try { return await one(distro, r.Llm, r.Directory); }
        catch (Exception e) when (e is not OutOfMemoryException) { return AccountLimits.Unknown; }
    }

    private readonly record struct PendingLimits(AccountLimitsProbe.Request Request, TaskCompletionSource<AccountLimits> Answer);
    private List<PendingLimits>? _limitsBatch;
    private int _limitsBatchThread;

    /// <summary>
    /// Runs <paramref name="start"/>, collecting the account reads it starts on this thread, then reads them all with one
    /// <see cref="ReadAllAccountLimitsAsync"/> (#493). Nested calls join the outer batch.
    /// </summary>
    internal Task BatchLimitReads(Func<Task> start)
    {
        var thread = Environment.CurrentManagedThreadId;
        if (_limitsBatch is not null && _limitsBatchThread == thread) return start();
        var batch = new List<PendingLimits>();
        Task started;
        _limitsBatchThread = thread;
        _limitsBatch = batch;
        try { started = start(); }
        finally { _limitsBatch = null; }
        if (batch.Count > 0) _ = AnswerBatch(batch);
        return started;
    }

    private async Task AnswerBatch(List<PendingLimits> batch)
    {
        IReadOnlyList<AccountLimits>? answers = null;
        try { answers = await ReadAllAccountLimitsAsync(batch.Select(p => p.Request).ToList()); }
        catch (Exception e) when (e is not OutOfMemoryException) { /* every account reads as Unknown below */ }
        for (var i = 0; i < batch.Count; i++)
            batch[i].Answer.TrySetResult(answers is not null && answers.Count == batch.Count ? answers[i] : AccountLimits.Unknown);
    }
    internal ClaudeFableUsage FableUsage { get; set; } = new();

    /// <summary>Off until the real app starts its background checks (#274): each read starts a Codex app-server, which tests never do.</summary>
    internal bool CodexResetsEnabled { get; set; }

    /// <summary>
    /// Reads a Codex account's resets (#274) and monthly credit limit (#297) through its app-server; tests replace it, and it only
    /// runs with <see cref="CodexResetsEnabled"/>.
    /// </summary>
    internal Func<string, string?, Task<CodexAppRead>> ReadCodexResets { get; set; } =
        (distro, directory) => Task.Run(() => CodexResets.Read(distro, directory));

    /// <summary>Redeems one Codex reset with an idempotency key (#274); tests replace it so no reset is ever used.</summary>
    internal Func<string, string?, Guid, Task<ResetOutcome>> ConsumeCodexReset { get; set; } =
        (distro, directory, key) => Task.Run(() => CodexResets.Consume(distro, directory, key));

    internal Task<CodexAppRead> ReadCodexResetsAsync(string? directory) =>
        directory is not null && !Accounts.IsValidDirectory(directory) ? Task.FromResult(CodexAppRead.None) : ReadCodexResets(_cfg.WslDistro, directory);

    internal Task<ResetOutcome> ConsumeCodexResetAsync(string? directory, Guid key) =>
        directory is not null && !Accounts.IsValidDirectory(directory) ? Task.FromResult(ResetOutcome.Failed) : ConsumeCodexReset(_cfg.WslDistro, directory, key);

    /// <summary>
    /// A redemption answered (#274), possibly off the UI thread: success in the status line, a failure in the error banner. A failure
    /// whose outcome is unknown offers "Försök igen" (<paramref name="retry"/>, the same attempt); a refusal only the agent settings.
    /// </summary>
    internal void ResetRedeemed(string cli, ResetOutcome outcome, string text, Action retry) => Dispatcher.UIThread.Post(() =>
    {
        if (CodexResets.Succeeded(outcome)) ShowStatus(text + " " + Loc.Get("account.reset.continue"));
        else if (outcome == ResetOutcome.Failed) ShowError(ErrorKind.LimitReset, text, retry);
        else ShowError(ErrorKind.LimitResetRefused, text);
        AccountLimitsChanged(cli);
    });

    internal Task<AccountLimits> ReadAccountLimitsAsync(string llm, string? directory)
    {
        if (directory is not null && !Accounts.IsValidDirectory(directory)) return Task.FromResult(AccountLimits.Unknown);
        if (_limitsBatch is { } batch && _limitsBatchThread == Environment.CurrentManagedThreadId)
        {
            // Answered inline when the read completes at once (tests' fakes), so a refresh then completes at once, as before #493.
            var answer = new TaskCompletionSource<AccountLimits>();
            batch.Add(new PendingLimits(new AccountLimitsProbe.Request(llm, directory), answer));
            return answer.Task;
        }
        if (ReadAllAccountLimits is null) return ReadAccountLimits(_cfg.WslDistro, llm, directory);
        return ReadOneOfAll(llm, directory);
    }

    private async Task<AccountLimits> ReadOneOfAll(string llm, string? directory) =>
        await ReadAllAccountLimitsAsync([new AccountLimitsProbe.Request(llm, directory)]) is [var one] ? one : AccountLimits.Unknown;

    /// <summary>
    /// Reads the tab's Claude account's model windows (#430: for every Claude tab, not only one on Fable), so the model choice and
    /// popup know a model's level before it is chosen. At most every <see cref="ClaudeFableUsage.Interval"/> per account.
    /// </summary>
    internal void RefreshFableQuota(TabViewModel tab)
    {
        if (AccountLimitsEnabled && tab.Llm == "claude" && Tabs.Contains(tab) && tab.QuotaAccountKey is { } key)
            _ = ReadFableQuotaAsync(key);
    }

    /// <summary>#782: the account has just logged in, so its plan limits are read now instead of at the next interval.</summary>
    internal Task RefreshLimitsAfterLoginAsync(string cli, string? directory)
    {
        if (!AccountLimitsEnabled || !Accounts.HasLogin(cli)) return Task.CompletedTask;
        if (cli == "agy")
        {
            lock (_agentLimitsLock) { _agyAttemptedAt = DateTimeOffset.MinValue; _agyReadFailures = 0; }
            return RefreshAgyQuotaAsync();
        }
        if (cli == "codex") return AccountsEditor("codex")!.RefreshResetsAsync(force: true, new HashSet<string> { directory ?? "" });
        FableUsage.Expire(_cfg.WslDistro, directory);
        return ReadFableQuotaAsync(directory ?? "");
    }

    /// <summary>Whether BoosterAI itself asks the agent for its plan limits, beside the values the agent saved.</summary>
    private bool AsksForLimits(string cli) => _sampleOldLimits || AccountLimitsEnabled
        && cli switch { "codex" => CodexResetsEnabled, "agy" => AgyQuotaEnabled, _ => true };

    private async Task ReadFableQuotaAsync(string key)
    {
        if (key != "" && !Accounts.IsValidDirectory(key)) return;
        var distro = _cfg.WslDistro;
        var generation = _quotaGeneration;
        try
        {
            var report = await FableUsage.ReadReportAsync(distro, key == "" ? null : key, LimitsClock());
            if (distro != _cfg.WslDistro || generation != _quotaGeneration) return;
            AccountsEditor("claude")?.ApplyUsageReport(key, report, FableUsage.Status(distro, key == "" ? null : key));
            if (report is not null)
            {
                var limits = new AccountLimits(report.Session, report.Week, report.Credits, report.At) { Fable = report.Fable };
                ObserveQuotaLifecycle(distro, "claude", key, limits);
                CheckFableSaveNotice(distro, key, limits);
            }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { /* Keep the shared limit windows available. */ }
        // #430: the Accounts page's Fable row follows the read too.
        if (AccountsEditor("claude") is { } editor) Dispatcher.UIThread.Post(() => { foreach (var row in editor.Rows) row.RefreshLimits(); });
        AccountLimitsChanged("claude");
    }

    /// <summary>
    /// Claude's status line carries no usage credits (#428), so they come from the structured /usage read beside the Fable window.
    /// Credits only matter near a used-up window, so a read (at most every <see cref="ClaudeFableUsage.Interval"/> per account) starts
    /// once a window has reached <see cref="CreditsReadAt"/>; the last read's credits apply at once, and <paramref name="arrived"/>
    /// runs when a read started here answers, so the caller can apply them. Never waits for the process.
    /// </summary>
    internal AccountLimits WithClaudeCredits(string? directory, AccountLimits limits, Action arrived)
    {
        if (directory is not null && !Accounts.IsValidDirectory(directory)) return limits;
        var now = LimitsClock();
        var current = limits.AsOf(now);
        if (current.Session?.UsedPercent >= CreditsReadAt || current.Week?.UsedPercent >= CreditsReadAt)
        {
            var read = FableUsage.ReadReportAsync(_cfg.WslDistro, directory, now);
            if (!read.IsCompleted) _ = read.ContinueWith(_ => arrived(), TaskScheduler.Default);
        }
        return FableUsage.LastReport(_cfg.WslDistro, directory)?.Credits is { } credits && credits != limits.Credits
            ? limits with { Credits = credits } : limits;
    }

    /// <summary>The used share from which a Claude reading also asks /usage for the account's credits (#428).</summary>
    internal const double CreditsReadAt = 90;

    internal bool AgyQuotaEnabled { get; set; }
    internal Func<string, Task<AccountLimits>> ReadAgyQuota { get; set; } =
        distro => Task.Run(() => AgyQuotaReader.Read(distro));
    private DateTimeOffset _agyAttemptedAt = DateTimeOffset.MinValue;
    private int _agyReadFailures;
    private bool _agyReading;

    internal async Task RefreshAgyQuotaAsync()
    {
        if (!AccountLimitsEnabled || !AgyQuotaEnabled) return;
        var now = LimitsClock();
        var distro = _cfg.WslDistro;
        var generation = _quotaGeneration;
        lock (_agentLimitsLock)
        {
            if (_agyReading || now - _agyAttemptedAt < QuotaRefresh.RetryInterval(_agyReadFailures)
                && !QuotaRefresh.CrossedReset(AgentLimitsOf("agy"), _agyAttemptedAt, now)) return;
            _agyReading = true;
            _agyAttemptedAt = now;
        }
        AccountLimits result;
        try { result = await ReadAgyQuota(distro); }
        catch (Exception e) when (e is not OutOfMemoryException) { result = AccountLimits.Unknown with { RefreshStatus = QuotaReadStatus.Failed }; }
        if (distro != _cfg.WslDistro || generation != _quotaGeneration) return;
        lock (_agentLimitsLock)
        {
            _agyReading = false;
            _agyReadFailures = result.RefreshStatus == QuotaReadStatus.Current ? 0 : QuotaRefresh.CountFailure(_agyReadFailures, result.RefreshStatus);
            StoreAgentLimits("agy", result.RefreshStatus == QuotaReadStatus.Current ? result with { At = now } : result);
        }
        AccountLimitsChanged("agy");
        CheckQuota("agy", "", null, AgentLimitsOf("agy"), distro);
    }

    private void StoreAgentLimits(string cli, AccountLimits incoming)
    {
        var previous = _agentLimits.GetValueOrDefault(cli) ?? AccountLimits.Unknown;
        _agentLimits[cli] = incoming.At is null || previous.At > incoming.At
            ? incoming.RefreshStatus == QuotaReadStatus.Unchecked ? previous : previous with { RefreshStatus = incoming.RefreshStatus }
            : AgentAccountsViewModel.AfterSnapshot(previous, incoming);
    }

    private readonly Dictionary<string, AccountLimits> _agentLimits = [];
    private readonly HashSet<string> _readingAgents = [];
    private readonly object _agentLimitsLock = new();

    private AccountLimits AgentLimitsOf(string cli)
    {
        lock (_agentLimitsLock) return _agentLimits.GetValueOrDefault(cli) ?? AccountLimits.Unknown;
    }

    private bool _sampleLimits, _sampleOldLimits;

    private async Task RefreshSingleAgentLimitsAsync(string cli)
    {
        if (!AccountLimitsEnabled || !AccountLimitsProbe.Supports(cli)) return;
        lock (_agentLimitsLock) { if (!_readingAgents.Add(cli)) return; }
        var distro = _cfg.WslDistro;
        var generation = _quotaGeneration;
        AccountLimits result;
        try { result = await ReadAccountLimitsAsync(cli, null); }
        catch (Exception e) when (e is not OutOfMemoryException) { result = AccountLimits.Unknown; }
        if (distro != _cfg.WslDistro || generation != _quotaGeneration) return;
        lock (_agentLimitsLock)
        {
            _readingAgents.Remove(cli);
            StoreAgentLimits(cli, result);
        }
        AccountLimitsChanged(cli);
        CheckQuota(cli, "", null, result, distro);
    }

    private readonly QuotaWarnings _quotaWarnings = new();

    /// <summary>
    /// A limits reading answered (#211): shows a non-modal notice for each plan window that has just crossed below the configured
    /// share left, once per window and account (see <see cref="QuotaWarnings"/>). May run off the UI thread.
    /// </summary>
    internal void CheckQuota(string cli, string key, string? accountName, AccountLimits limits, string? distro = null)
    {
        // Observe first, including accounts no tab currently selects and before an automatic switch can replace a launch.
        // The shared Claude snapshot can have credits merged from an older /usage report. Only that report proves credit access.
        ObserveQuotaLifecycle(distro ?? _cfg.WslDistro, cli, key, limits, creditsVerified: cli != "claude");
        if (distro is not null && distro != _cfg.WslDistro) return;
        // The save notice to running agents (#275, CheckSaveNotice) has its own setting and threshold.
        CheckSaveNotice(cli, key, accountName, limits);
        // #541: only an account that a running tab uses warns. One that a tab has only chosen can still report a recovery.
        var running = HasRunningQuotaAccount(cli, key);
        if (!running && !QuotaWatched(cli, key)) return;
        WarnQuota(cli, key, accountName, limits, warn: running);
        CheckModelSwitch(cli, key, accountName, limits);
    }

    /// <summary>Sends a system notification (#239); tests replace it so no real notification is shown.</summary>
    internal Action<string, string> QuotaNotify { get; set; } = Notifier.Show;

    private void WarnQuota(string cli, string key, string? accountName, AccountLimits limits, bool notify = true, bool warn = true)
    {
        if (!_cfg.QuotaWarn) return;
        var now = LimitsClock();
        var changes = _quotaWarnings.Evaluate(Loc.Display("llm", cli), cli + "\0" + key, accountName, limits, now, QuotaWarnings.RemainingThreshold(_cfg.QuotaWarnUsed()), warn);
        if (notify)
        {
            // Same once-per-window rule as the in-app notice; a notification never takes focus (#239).
            // The Notifications setting gates the toasts, Sound effects the sounds; the in-app bar below is neither.
            // A visible main window skips both (#325); the warnings stay recorded as given, so they are not sent later.
            var allow = AllowInfoNotification();
            foreach (var w in changes.Warnings) { if (_cfg.Notifications && allow) QuotaNotify("BoosterAI", w.Text(now)); }
            foreach (var r in changes.Recoveries) { if (_cfg.Notifications && allow) QuotaNotify("BoosterAI", r.Text()); }
            if (allow && changes.Warnings.Count > 0) PlaySound(SoundEffect.QuotaLow);
            if (allow && changes.Recoveries.Count > 0) PlaySound(SoundEffect.QuotaBack);
        }
        if (changes.Warnings.Count == 0) return;
        var fresh = changes.Warnings;
        Dispatcher.UIThread.Post(() =>
        {
            foreach (var w in fresh) Quota.Show(w, now, notify ? (cli, key) : null);
            UpdateQuotaNotices();
        });
    }

    /// <summary>The warning bars follow the tabs (#541): hidden while none runs on the account, back when one does, unless the user closed them.</summary>
    internal void UpdateQuotaNotices()
    {
        foreach (var notice in Quota.Items)
            if (notice.Source is var (cli, key)) notice.IsShown = HasRunningQuotaAccount(cli, key);
    }

    /// <summary>
    /// Whether a tab or subtab has chosen this agent and account now (#238), running or not. Agents and accounts no tab uses are still
    /// read for the Agent list (#214) but never warn. Off the UI thread the tab list may change meanwhile; a snapshot that fails just skips this reading.
    /// </summary>
    private bool QuotaWatched(string cli, string key)
    {
        try { return Tabs.ToList().Any(t => t.Llm == cli && (t.QuotaAccountKey ?? "") == key); }
        catch (InvalidOperationException) { return false; }
    }

    /// <summary>Screenshots (--fake-quota): two invented readings that just fell below the threshold, through the real check.</summary>
    internal void ShowSampleQuota()
    {
        var now = LimitsClock();
        var hour = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, now.Offset);
        WarnQuota("claude", "/work/a", "Privat", new(new LimitWindow(96, hour.AddHours(1).AddMinutes(40), 300), new LimitWindow(41, hour.AddDays(3), 10080), null, hour), notify: false);
        WarnQuota("codex", "", null, new(new LimitWindow(30, hour.AddHours(2), 300), new LimitWindow(97, hour.AddDays(2).AddHours(3), 10080), null, hour), notify: false);
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>Codex's reset count of an account (#285) from the Accounts page's reading; null for other agents and while unknown.</summary>
    internal ResetCredits? ResetsOf(string cli, string key) => cli == "codex" ? AccountsEditor(cli)?.ResetsOf(key) : null;
    /// <summary>A Codex account's monthly credit limit (#297), past its reset time dropped; null otherwise.</summary>
    internal MonthlyCredits? MonthlyCreditsOf(string cli, string key) =>
        cli == "codex" && AccountsEditor(cli)?.MonthlyOf(key) is { } m && !(m.ResetsAt <= LimitsClock()) ? m : null;

    /// <summary>A reset reading or redemption changed the counts: the tabs' status popups follow.</summary>
    internal void ResetsChanged(string cli)
    {
        ModelGaugesChanged();
        if (cli == "codex") Dispatcher.UIThread.Post(() => { foreach (var tab in Tabs.ToList()) tab.RaiseLlms(); });
    }

    /// <summary>
    /// The plan-limit indicator of an account or single-account agent in the Agent boxes (#200, #206), from the same reading
    /// the Accounts page shows (one per account/agent, never per row); null for agents without limits and while unknown.
    /// </summary>
    /// <remarks><paramref name="fableInfo"/> (#430): a Claude tab on another model also lists the Fable window, without it counting.</remarks>
    internal LimitIndicator? LimitIndicatorOf(string cli, string key, bool includeFable = false, bool fableInfo = false) =>
        Accounts.Supports(cli) && AccountsEditor(cli) is { } editor
            ? LimitIndicator.For(SelectedLimits(editor, cli, key, includeFable || fableInfo), LimitsClock(), includeFable, fableInfo && cli == "claude")
        : AccountLimitsProbe.Supports(cli) ? LimitIndicator.For(AgentLimitsOf(cli), LimitsClock())
        : null;

    internal (LimitWindow Window, DateTimeOffset? At)? FableOf(string key) =>
        FableUsage.LastReport(_cfg.WslDistro, key == "" ? null : key) is { Fable: { } fable } report && !(fable.ResetsAt <= LimitsClock())
            ? (fable, report.At) : null;

    private AccountLimits SelectedLimits(AgentAccountsViewModel editor, string cli, string key, bool includeFable)
    {
        var limits = editor.LimitsOf(key);
        return cli == "claude" && includeFable
            ? limits with { Fable = FableUsage.LastRead(_cfg.WslDistro, key == "" ? null : key) ?? limits.Fable }
            : limits;
    }

    /// <summary>
    /// The Agent list's "Okänd"/"Troligen återställd" with its reason (#214) for a limit-capable agent or account without a known level;
    /// null when a level is known, for agents without limits, and while limits are not read at all (tests, plain screenshots).
    /// </summary>
    internal LimitNote? LimitNoteOf(string cli, string key)
    {
        if (!AccountLimitsProbe.Supports(cli) || !AccountLimitsEnabled && !_sampleLimits) return null;
        var limits = Accounts.Supports(cli) && AccountsEditor(cli) is { } editor ? editor.LimitsOf(key) : AgentLimitsOf(cli);
        var now = LimitsClock();
        return LimitIndicator.For(limits, now) is null ? LimitIndicator.Note(limits, now, Loc.Get("account.limit.tip." + cli)) : null;
    }

    /// <summary>Screenshots (--fake-limits): invented limits for every limit-capable agent, also shown in the main window (#200, #206).</summary>
    internal void ShowSampleLimitsForAll()
    {
        _sampleLimits = true;
        foreach (var cli in Catalog.Llms.Where(Accounts.Supports)) AccountsEditor(cli)!.ShowSampleLimits(cli);
        var now = LimitsClock();
        var hour = new DateTimeOffset(now.Year, now.Month, now.Day, now.Hour, 0, 0, now.Offset);
        lock (_agentLimitsLock)
            _agentLimits["agy"] = new(new LimitWindow(28, hour.AddHours(2).AddMinutes(45), 300),
                new LimitWindow(44, hour.AddDays(4).AddHours(1), 10080), null, hour.AddMinutes(-8));
        AccountLimitsChanged("agy");
    }

    /// <summary>Screenshots (--fake-old-limits, #782): current levels for claude, a codex login that expired and agy's values from the last run.</summary>
    internal void ShowSampleOldLimits()
    {
        ShowSampleLimitsForAll();
        _sampleOldLimits = true;
        var now = LimitsClock();
        foreach (var cli in new[] { "claude", "codex" })
        {
            var editor = AccountsEditor(cli)!;
            editor.SetSampleLimits(cli, editor.LimitsOf(editor.Rows[0].Key) with
                { At = cli == "claude" ? now : now.AddDays(-2), RefreshStatus = cli == "claude" ? QuotaReadStatus.Current : QuotaReadStatus.Authentication });
        }
        lock (_agentLimitsLock) _agentLimits["agy"] = _agentLimits["agy"] with { At = now.AddHours(-9) };
        RefreshModelGauges();
    }

    /// <summary>
    /// Screenshots (--fake-usage-history, #349): invented usage history for every tab's agent and account with a known level, ending at
    /// that level: three active stretches over the last 20 hours, each 5 h window rising from 0 after its reset, tab starts at each
    /// stretch and a restart, and a last hour at about twice the normal pace (the burn-rate warning). Memory only; nothing is written.
    /// </summary>
    internal void ShowSampleUsageHistory()
    {
        var now = LimitsClock();
        foreach (var tab in Tabs.Where(t => AccountLimitsProbe.Supports(t.Llm) && t.QuotaAccountKey is not null).ToList())
        {
            var key = tab.QuotaAccountKey!;
            var limits = Accounts.Supports(tab.Llm) && AccountsEditor(tab.Llm) is { } editor ? SelectedLimits(editor, tab.Llm, key, tab.Llm == "claude") : AgentLimitsOf(tab.Llm);
            if (UsageSample.From(limits) is not { } last || last.S is not { } level || last.Sr is not { } reset) continue;
            UsageHistory.Set(tab.Llm, key, SampleUsage(last, level, reset, last.W ?? 40, now));
        }
        Dispatcher.UIThread.Post(() => { foreach (var tab in Tabs) tab.RaiseLlms(); });
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>
    /// Screenshots (--fake-usage-today, #474): for every claude and codex account with a known level, an invented reading 20 minutes
    /// before local midnight, so the start page's model gauges show today's part: the 5 h window then belonged to an earlier window (all
    /// of it is today's), the week, Fable and spend limit were 18, 12 and 9 points lower with the same reset times. #478: the first claude
    /// account also gets usage credits (31 of 50 used) and the first codex account a monthly credit limit (1,200 of 5,000 credits) unless
    /// a sample already set them, each 7 points lower before midnight, so the credit rows show their today part too. agy keeps no
    /// history, so its box shows the plain meters. Memory only; nothing is written.
    /// </summary>
    internal void ShowSampleUsageToday()
    {
        var now = LimitsClock();
        var midnight = TodayUsage.Midnight(now);
        var t = midnight.AddMinutes(-20).ToUnixTimeSeconds();
        if (AccountsEditor("claude") is { Rows.Count: > 0 } claude && claude.LimitsOf(claude.Rows[0].Key) is { At: not null } first
            && UsageSample.CreditsShare(first.Credits) is null)
            claude.SetSampleLimits("claude", first with { Credits = new LimitCredits(true, false, null) { Used = 31m, Limit = 50m, Currency = "USD" } });
        if (AccountsEditor("codex") is { Rows.Count: > 0 } codex && codex.MonthlyOf(codex.Rows[0].Key) is null)
            codex.SetSampleMonthly(new MonthlyCredits(5000m, 1200m, 24, new DateTimeOffset(now.Year, now.Month, 1, 0, 0, 0, now.Offset).AddMonths(1)));
        foreach (var cli in new[] { "claude", "codex" })
        {
            if (AccountsEditor(cli) is not { } editor) continue;
            foreach (var key in editor.Rows.Select(r => r.Key).ToList())
            {
                var limits = SelectedLimits(editor, cli, key, includeFable: cli == "claude").AsOf(now);
                if (UsageSample.From(limits, MonthlyCreditsOf(cli, key)) is not { } current) continue;
                static double? Less(double? level, double by) => level is { } l ? Math.Max(0, l - by) : null;
                var before = current with
                {
                    T = t, S = current.S is null ? null : 40, Sr = current.S is null ? null : t + 30 * 60,
                    W = Less(current.W, 18), F = Less(current.F, 12), P = Less(current.P, 9), E = Less(current.E, 7), M = Less(current.M, 7),
                };
                UsageHistory.Set(cli, key, new UsageSeries { Samples = [before, current with { T = Math.Max(t + 60, now.ToUnixTimeSeconds() - 120) }] });
            }
        }
        RefreshModelGauges();
    }

    private static UsageSeries SampleUsage(UsageSample last, double level, long reset, double week, DateTimeOffset now)
    {
        const long Step = 600, Hour = 3600;
        // The reading is taken just now, so the last hour shows the faster pace.
        var t0 = now.ToUnixTimeSeconds() - 120;
        last = last with { T = t0 };
        var windowStart = Math.Min(reset - 5 * Hour, t0 - Hour - Step);
        // Two earlier stretches with their own 5 h windows (peaks 30 % and 45 %), then the current window up to the reading.
        var stretches = new (long From, long To, double Peak)[] { (t0 - 20 * Hour, t0 - 17 * Hour, 30), (t0 - 12 * Hour, t0 - 9 * Hour, 45) };
        var points = new List<(long T, double S, long Sr)>();
        foreach (var (from, to, peak) in stretches)
            for (var t = from; t <= to; t += Step) points.Add((t, peak * (t - from) / (to - from), from + 5 * Hour));
        // The current window: a calm pace, then the last hour at about twice it.
        var calmUntil = t0 - Hour;
        var calmLevel = Math.Max(0, level - 25);
        for (var t = Math.Max(windowStart, t0 - 4 * Hour); t < t0; t += Step)
            points.Add((t, t <= calmUntil ? calmLevel * (t - windowStart) / Math.Max(1, calmUntil - windowStart) : calmLevel + (level - calmLevel) * (t - calmUntil) / Hour, reset));
        points.Add((t0, level, reset));
        var steps = points.Zip(points.Skip(1), (a, b) => b.Sr == a.Sr ? Math.Max(0, b.S - a.S) : b.S).ToList();
        var weekLevel = Math.Max(0, week - steps.Sum() * 0.3);
        var series = new UsageSeries();
        for (var i = 0; i < points.Count - 1; i++)
        {
            if (i > 0) weekLevel += steps[i - 1] * 0.3;
            // Claude's Fable quota (#350's detail view shows it for any claude account) follows the week at its own level.
            double? fable = last.F is { } f ? Math.Round(Math.Min(100, f * weekLevel / Math.Max(1, week)), 1) : null;
            series.Samples.Add(new UsageSample(points[i].T, Math.Round(points[i].S, 1), points[i].Sr, Math.Round(weekLevel, 1), last.Wr, fable, last.Fr));
        }
        series.Samples.Add(last);
        series.Starts.AddRange([stretches[0].From, stretches[1].From, Math.Max(windowStart, t0 - 4 * Hour), t0 - 2 * Hour]);
        return series;
    }

    /// <summary>
    /// Screenshots (--fake-limit-change): after <see cref="ShowSampleLimitsForAll"/>, a new reading arrives as if the window had just come
    /// back: the first claude/codex account is 5 % fuller (the status column "(-5%)"), agy 5 % emptier ("(+5%)"). The clock is then
    /// held <paramref name="seconds"/> after it, so the picture shows the animation midway.
    /// </summary>
    internal void ShowSampleLimitChange(double seconds)
    {
        var start = LimitsClock();
        LimitsClock = () => start;
        ArmLimitAnimations();
        var hour = new DateTimeOffset(start.Year, start.Month, start.Day, start.Hour, 0, 0, start.Offset);
        foreach (var cli in Catalog.Llms.Where(Accounts.Supports))
            AccountsEditor(cli)!.SetSampleLimits(cli,
                new(new LimitWindow(42, hour.AddHours(3).AddMinutes(20), 300), new LimitWindow(67, hour.AddDays(3).AddHours(2), 10080), null, hour.AddMinutes(-1))
                    { Fable = cli == "claude" ? new LimitWindow(87.5, hour.AddDays(3).AddHours(2)) : null });
        lock (_agentLimitsLock)
            _agentLimits["agy"] = new(new LimitWindow(20, hour.AddHours(2).AddMinutes(45), 300), new LimitWindow(39, hour.AddDays(4).AddHours(1), 10080), null, hour.AddMinutes(-1));
        AccountLimitsChanged("agy");
        LimitsClock = () => start.AddSeconds(seconds);
        StartLimitAnimationFramesForScreenshot();
    }

    private readonly Dictionary<string, string> _limitSignature = [];
    private readonly object _limitSignatureLock = new();

    /// <summary>A read answered: every tab's Agent box follows when what it shows changed (a reset window also changes it).</summary>
    internal void AccountLimitsChanged(string cli)
    {
        if (!AccountLimitsProbe.Supports(cli)) return;
        ModelGaugesChanged(); // #441: accounts without tabs must refresh their cards too.
        var keys = (Accounts.Supports(cli) ? new[] { "" }.Concat(AccountsFor(cli).Select(a => a.Directory)) : new[] { "" }).ToList();
        ObserveLimitLevels(cli, keys);
        RecordUsage(cli, keys);
        var signature = string.Join("|", keys.Select(k => LimitIndicatorOf(cli, k, includeFable: true) is { } i ? i.Caption + i.Warn + i.Tip + i.Stale
            : LimitNoteOf(cli, k) is { } n ? n.Caption + n.Tip : "-"));
        lock (_limitSignatureLock)
        {
            if (_limitSignature.TryGetValue(cli, out var old) && old == signature) return;
            _limitSignature[cli] = signature;
        }
        Dispatcher.UIThread.Post(() => { foreach (var tab in Tabs) tab.RaiseLlms(); });
    }

    private int _quotaGeneration;

    internal void ResetAccountLimitsForDistro()
    {
        _quotaGeneration++;
        _limitsRefreshed = _idleLimitsRefreshed = _agyAttemptedAt = DateTimeOffset.MinValue;
        _agyReading = false; _agyReadFailures = 0;
        foreach (var editor in _accountEditors.Values) editor.ResetQuotaForDistro();
        lock (_agentLimitsLock) { _agentLimits.Clear(); _readingAgents.Clear(); }
        ModelGaugesChanged();
    }

    private DateTimeOffset _limitsRefreshed = DateTimeOffset.MinValue;
    private DateTimeOffset _idleLimitsRefreshed = DateTimeOffset.MinValue;

    /// <summary>
    /// The least time between refreshes requested by tab activity, activation or the background timer. Disk snapshots batch into
    /// one process; network status readers have their own per-account cadence.
    /// </summary>
    internal static readonly TimeSpan LimitsRefreshInterval = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How often agents that no running tab uses are read (#214, #682). Their snapshot only changes when the agent runs elsewhere, so a slower pace
    /// keeps the extra shells few; the window's own reset is noticed on every refresh without a read.
    /// </summary>
    internal static readonly TimeSpan IdleLimitsInterval = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Reads the plan limits of every account/agent (#200, #205, #206), all in one process (#493): the agents a running tab uses on every refresh (#682: a configured tab that is not running does not count), and the
    /// other installed limit-capable agents with all their accounts every <see cref="IdleLimitsInterval"/> (#214), so the Agent list
    /// also knows accounts no tab uses. Before the first setup check every limit-capable agent counts as installed (a missing one
    /// reads as Unknown). The main window asks on activation and when monitored tab activity changes (at most every
    /// <see cref="LimitsRefreshInterval"/>), and every 30 seconds even while hidden. <paramref name="force"/> skips that wait,
    /// not the idle interval or the status readers' own cadence.
    /// </summary>
    internal Task RefreshAccountLimitsAsync(bool force = false)
    {
        ModelGaugesChanged(); // #431: the gauges' reset times follow the clock
        if (!AccountLimitsEnabled) return Task.CompletedTask;
        var now = LimitsClock();
        if (!force && now - _limitsRefreshed < LimitsRefreshInterval) return Task.CompletedTask;
        _limitsRefreshed = now;
        _ = RefreshRatesAsync(); // #294: a daily rate for the chosen currency; nothing to do with USD or a fresh cache
        var used = Tabs.Where(t => t.IsRunning).Select(t => t.Llm).Distinct().Where(AccountLimitsProbe.Supports).ToList();
        var status = Setup.Status;
        var idle = Catalog.Llms.Where(c => AccountLimitsProbe.Supports(c) && !used.Contains(c) && (!status.Checked || status.Cli(c)?.Installed == true)).ToList();
        if (idle.Count > 0 && now - _idleLimitsRefreshed >= IdleLimitsInterval) _idleLimitsRefreshed = now;
        else idle.Clear();
        // Network status reads have their own per-account cadence and reset checks, independent of disk snapshot polling.
        var activeReads = new List<Task>();
        if (!status.Checked || status.Cli("codex")?.Installed == true)
            activeReads.Add(AccountsEditor("codex")!.RefreshResetsAsync());
        if (!status.Checked || status.Cli("agy")?.Installed == true) activeReads.Add(RefreshAgyQuotaAsync());
        // #493: every account of every agent read now in one process.
        var reads = new List<Task>();
        _ = BatchLimitReads(() =>
        {
            reads.AddRange(used.Concat(idle)
                .Select(c => Accounts.Supports(c) ? AccountsEditor(c)!.RefreshLimitsAsync() : RefreshSingleAgentLimitsAsync(c)));
            return Task.CompletedTask;
        });
        // #441: read model windows for every available Claude account, including those without a tab. The reader caches each
        // account for five minutes and deduplicates in-flight reads. Completion updates the cards directly, without a tab.
        if (!status.Checked || status.Cli("claude")?.Installed == true)
            foreach (var row in AccountsEditor("claude")!.Rows.ToList())
                _ = ReadFableQuotaAsync(row.Key);
        // Agents not read now still follow the clock: a window whose reset time passed shows "Troligen återställd".
        foreach (var cli in Catalog.Llms.Where(AccountLimitsProbe.Supports).Except(used).Except(idle)) AccountLimitsChanged(cli);
        return Task.WhenAll(reads.Concat(activeReads));
    }

    /// <summary>An account's login status once a check in Settings has answered (#194); null while unknown to BoosterAI.</summary>
    internal AccountLoginStatus? KnownLoginStatus(string cli, string key) =>
        _accountEditors.TryGetValue(cli, out var editor) && editor.HasStatus(key) ? editor.StatusOf(key) : null;

    /// <summary>A check answered (possibly off the UI thread): the Agent boxes' account tooltips follow on the UI thread.</summary>
    internal void AccountStatusChanged(string cli) => Dispatcher.UIThread.Post(() =>
    {
        if (AccountsFor(cli).Count == 0) return; // no Agent box shows this agent's accounts
        foreach (var tab in Tabs) tab.RaiseLlms();
    });

    internal int TabsUsingAccount(string cli, string id) => Tabs.Count(t => t.Llm == cli && t.Account == id);

    internal AgentAccount AddAccount(string cli, string name)
    {
        var account = Accounts.Create(_cfg.Accounts, cli, name);
        _cfg.Accounts.Add(account);
        AccountsEdited(cli);
        ShowStatus(Loc.Format("account.added", account.Name, Loc.Display("llm", cli)));
        return account;
    }

    /// <summary>Tabs that used the account switch to the default account; running ones then show that they changed.</summary>
    internal void RemoveAccount(AgentAccount account)
    {
        _cfg.Accounts.Remove(account);
        var moved = Tabs.Where(t => t.Llm == account.Agent && t.Account == account.Id).ToList();
        foreach (var tab in moved) tab.Account = "";
        AccountsEdited(account.Agent);
        ShowStatus(moved.Count == 0 ? Loc.Format("account.removed", account.Name, account.Directory)
            : Loc.Format("account.removed.tabs", account.Name, account.Directory, Loc.FormatCount("account.tabs", moved.Count)));
    }

    /// <summary>Accounts changed in Settings: the rows' choices follow, the config is saved and Codex's metadata is read again.</summary>
    internal void AccountsEdited(string cli)
    {
        ModelGaugesChanged();
        foreach (var tab in Tabs) tab.AccountsChanged();
        AssistantChoiceChanged();
        if (_accountEditors.TryGetValue(cli, out var editor)) editor.RefreshUsage();
        Save();
        if (cli == "codex" && _setupEnabled && Setup.Status.Cli("codex")?.Installed == true) _ = LoadCompactMetadataAsync(_cfg.WslDistro);
    }

    /// <summary>Opens a visible tab that runs the agent's login with the account's variable (#186), like the CLI installs.</summary>
    public void LoginAccount(AgentAccount account) =>
        OpenLoginTab(account.Agent, account.Name, account, marker => Accounts.LoginScript(account, marker),
            Accounts.IsValidDirectory(account.Directory) ? null : Loc.Format("err.accountDirectory", account.Name, account.Directory),
            () => LoginAccount(account));

    /// <summary>The same for the default account (#193): the agent's own directory, no variable.</summary>
    public void LoginDefaultAccount(string agent, string name) =>
        OpenLoginTab(agent, name, null, marker => Accounts.DefaultLoginScript(agent, name, marker), null, () => LoginDefaultAccount(agent, name));

    private void OpenLoginTab(string agent, string name, AgentAccount? account, Func<string?, string> script, string? invalid, Action retry)
    {
        // The tab writes its exit code to a marker file under the session root (#306); the watcher below sees it. No marker
        // when the path cannot go into a script: the tab then still closes itself, BoosterAI just does not re-check.
        string? winMarker = null, wslMarker = null;
        if (invalid is null && AccountStatusEnabled)
        {
            try
            {
                var dir = Path.Combine(TabSession.DefaultRoot, "login");
                Directory.CreateDirectory(dir);
                winMarker = Path.Combine(dir, Guid.NewGuid().ToString("N") + ".done");
                wslMarker = OperatingSystem.IsWindows() ? PathMapping.ToWslPath(winMarker) : winMarker;
                if (wslMarker.IndexOfAny(['\n', '\r']) >= 0) winMarker = wslMarker = null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { winMarker = wslMarker = null; }
        }
        var cfg = new AppConfig
        {
            WslDistro = _cfg.WslDistro, LinuxTerminal = _cfg.LinuxTerminal, ZoomPercent = _cfg.ZoomPercent,
            Tabs = [new TabConfig { Name = Loc.Format("account.login.tab", name).Replace(';', ','), Directory = "~", Llm = Catalog.ShellOnly, Script = script(wslMarker) }],
        };
        var error = invalid ?? Launcher.Launch(cfg);
        var started = Loc.Format("account.login.started", name, Accounts.LoginCommand(agent));
        ShowLaunchOutcome(error, cfg.Tabs, retry, started);
        var notice = new LoginNotice(error == "" ? started : error, Failed: error != "", Running: error == "" && winMarker is not null);
        SetLoginNotice(agent, account?.Directory, notice);
        if (notice.Running) _ = WatchLoginAsync(agent, name, account, winMarker!, notice);
    }

    internal TimeSpan LoginPoll { get; set; } = TimeSpan.FromSeconds(1);
    internal TimeSpan LoginWatchLimit { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>
    /// Waits for the login tab's marker file (its exit code), then re-checks the account's login at once and tells the result in
    /// the status line (#306): calm and non-modal, no window is raised. Gives up quietly after <see cref="LoginWatchLimit"/>.
    /// </summary>
    internal async Task WatchLoginAsync(string agent, string name, AgentAccount? account, string marker, LoginNotice? notice = null)
    {
        try
        {
            var key = account?.Directory;
            var deadline = DateTime.UtcNow + LoginWatchLimit;
            string? text = null;
            while (DateTime.UtcNow < deadline)
            {
                try { text = File.Exists(marker) ? File.ReadAllText(marker).Trim() : null; }
                catch (IOException) { text = null; }
                if (!string.IsNullOrEmpty(text)) break;
                await Task.Delay(LoginPoll);
            }
            if (string.IsNullOrEmpty(text))
            {
                if (notice is not null && ReferenceEquals(LoginNoticeOf(agent, key), notice)) SetLoginNotice(agent, key, null);
                return;
            }
            try { File.Delete(marker); } catch (IOException) { }
            var code = int.TryParse(text, out var rc) ? rc : 1;
            // agy has no login status to ask for (#785): its command's exit code is the answer.
            var status = AccountsEditor(agent) is { } editor ? await editor.RecheckAsync(account) : new AccountLoginStatus(LoginState.LoggedIn);
            var display = Loc.Display("llm", agent);
            var result = code == 0 ? Loc.Format("account.login.result", name, display, status.Text)
                : Loc.Format("account.login.result.failed", name, display, code);
            ShowStatus(result);
            var done = new LoginNotice(result, Failed: code != 0, Running: code == 0);
            SetLoginNotice(agent, key, done);
            if (code != 0) return;
            try { await RefreshLimitsAfterLoginAsync(agent, key); }
            finally { if (ReferenceEquals(LoginNoticeOf(agent, key), done)) SetLoginNotice(agent, key, done with { Running = false }); }
        }
        catch (Exception e) when (e is not OutOfMemoryException) { /* a missed notice is harmless: the page re-checks when shown */ }
    }
}
