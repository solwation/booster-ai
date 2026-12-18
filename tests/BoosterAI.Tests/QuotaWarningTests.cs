using System.Text.Json;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#211: the low-quota warning fires once per window and account, re-arms on reset or rise, and is a setting.</summary>
[Collection(ConfigFileCollection.Name)]
public class QuotaWarningTests : IDisposable
{
    // The notice texts are Swedish unless a test says otherwise; Loc is global, so pin it and restore it.
    private readonly string _language = Loc.Language;

    public QuotaWarningTests() => Loc.Use("sv");

    public void Dispose() => Loc.Use(_language);

    private static readonly DateTimeOffset Now = new(2026, 11, 25, 10, 0, 0, TimeSpan.Zero);

    private static AccountLimits Limits(double? session, double? week, DateTimeOffset? sessionReset = null, DateTimeOffset? weekReset = null) =>
        new(session is { } s ? new LimitWindow(s, sessionReset ?? Now.AddHours(2), 300) : null,
            week is { } w ? new LimitWindow(w, weekReset ?? Now.AddDays(3), 10080) : null, null, Now);

    private static IReadOnlyList<QuotaWarning> Read(QuotaWarnings q, AccountLimits l, DateTimeOffset? now = null, int threshold = 5, string account = "a") =>
        q.Update("claude", account, null, l, now ?? Now, threshold);

    [Fact]
    public void CrossingBelowTheThresholdWarnsOncePerWindow()
    {
        var q = new QuotaWarnings();
        Assert.Empty(Read(q, Limits(90, 50)));
        var w = Assert.Single(Read(q, Limits(97, 50)));
        Assert.Equal(3, w.RemainingPercent);
        Assert.Equal("5 h", w.Window);
        Assert.Equal(Now.AddHours(2), w.ResetsAt);
        Assert.Empty(Read(q, Limits(98, 50))); // still below: no repeat
        Assert.Empty(Read(q, Limits(99, 50)));
    }

    [Fact]
    public void ExactlyTheThresholdIsNotBelow()
    {
        var q = new QuotaWarnings();
        Assert.Empty(Read(q, Limits(95, null))); // 5 % left, threshold 5
        Assert.Single(Read(q, Limits(96, null)));
    }

    [Fact]
    public void RisingAboveTheThresholdRearms()
    {
        var q = new QuotaWarnings();
        Assert.Single(Read(q, Limits(97, null)));
        Assert.Empty(Read(q, Limits(40, null))); // e.g. quota bought or window shortened
        Assert.Single(Read(q, Limits(98, null)));
    }

    [Fact]
    public void AResetWindowRearmsEvenWithoutAReadingAbove()
    {
        var q = new QuotaWarnings();
        Assert.Single(Read(q, Limits(97, null)));
        var later = Now.AddHours(3); // the window expired; the new one is already low
        var fresh = Read(q, Limits(96, null, later.AddHours(5)), later);
        Assert.Equal(later.AddHours(5), Assert.Single(fresh).ResetsAt);
        Assert.Empty(Read(q, Limits(96, null, later.AddHours(5)), later));
    }

    [Fact]
    public void UnknownOrExpiredWindowsNeitherWarnNorRearm()
    {
        var q = new QuotaWarnings();
        Assert.Single(Read(q, Limits(97, null)));
        Assert.Empty(Read(q, AccountLimits.Unknown)); // a failed read says nothing
        Assert.Empty(Read(q, Limits(97, null))); // and the same window does not warn again
        Assert.Empty(Read(q, Limits(97, null), Now.AddHours(3))); // already reset: dropped, no stale warning
    }

    [Fact]
    public void WindowsAndAccountsAreIndependent()
    {
        var q = new QuotaWarnings();
        var both = Read(q, Limits(97, 98));
        Assert.Equal(["5 h", "Vecka"], both.Select(w => w.Window));
        Assert.Empty(Read(q, Limits(97, 98)));
        Assert.Equal(2, Read(q, Limits(97, 98), account: "b").Count); // another account has its own state
        Assert.Empty(Read(q, Limits(97, 40))); // week rises, session stays quiet
        Assert.Single(Read(q, Limits(97, 99)));
    }

    [Fact]
    public void ThresholdIsClampedAndUsesTheRoundedShownValue()
    {
        var q = new QuotaWarnings();
        Assert.Empty(Read(q, Limits(95.4, null), threshold: 5)); // shows "5 % kvar"
        Assert.Single(Read(q, Limits(95.6, null), threshold: 5)); // shows "4 % kvar"
        Assert.Equal(1, QuotaWarnings.Normalize(0));
        Assert.Equal(50, QuotaWarnings.Normalize(99));
    }

    private static QuotaChanges Eval(QuotaWarnings q, AccountLimits l, DateTimeOffset? now = null) =>
        q.Evaluate("claude", "a", "Privat", l, now ?? Now, 5);

    [Fact]
    public void RecoveryIsReportedOnceAfterAWarningAndNeverWithoutOne()
    {
        var q = new QuotaWarnings();
        Assert.Empty(Eval(q, Limits(40, null)).Recoveries); // never warned
        Assert.Single(Eval(q, Limits(97, null)).Warnings);
        Assert.Empty(Eval(q, Limits(98, null)).Recoveries); // still low
        var back = Assert.Single(Eval(q, Limits(10, null)).Recoveries);
        Assert.Equal("5 h", back.Window);
        Assert.Equal(90, back.RemainingPercent);
        Assert.Empty(Eval(q, Limits(10, null)).Recoveries); // once per recovery
        Assert.Single(Eval(q, Limits(97, null)).Warnings); // a new drop warns and can recover again
        Assert.Single(Eval(q, Limits(0, null)).Recoveries);
    }

    [Fact]
    public void UsedUpWindowRecoversWhenAFreshReadingShowsAResetNotWhenTheClockPasses()
    {
        var q = new QuotaWarnings();
        Assert.Single(Eval(q, Limits(100, null)).Warnings);
        var later = Now.AddHours(3);
        Assert.Empty(Eval(q, Limits(100, null), later).Recoveries); // expired by the clock only: "Troligen återställd"
        var back = Assert.Single(Eval(q, Limits(2, null, later.AddHours(5)), later).Recoveries);
        Assert.Equal(98, back.RemainingPercent);
    }

    [Fact]
    public void RecoveryTextNamesAgentAccountWindowAndShare()
    {
        Assert.Equal("Nu har din claude (Privat) fått fler tokens: 5 h, 20 % använt", new QuotaRecovery("claude", "Privat", "5 h", 80).Text());
        Assert.Equal("Nu har din codex fått fler tokens: Vecka, 0 % använt", new QuotaRecovery("codex", null, "Vecka", 100).Text());
    }

    /// <summary>The tab runs with the agent and account chosen now, as after a start (#541).</summary>
    internal static void Run(TabViewModel tab)
    {
        tab.LaunchedAs = tab.ToConfig(forLaunch: true);
        tab.SetState(TabState.Running, null, activity: Activity.Idle);
    }

    private static (MainViewModel Vm, List<string> Sent) Watched(bool quotaWarn = true)
    {
        var sent = new List<string>();
        var vm = new MainViewModel(new AppConfig { QuotaWarn = quotaWarn, Tabs = [new() { Name = "Atlas", Llm = "claude" }] })
        {
            LimitsClock = () => Now,
            QuotaNotify = (_, body) => sent.Add(body),
        };
        Run(vm.Tabs[0]);
        return (vm, sent);
    }

    [Fact]
    public void LowQuotaIsAlsoSentAsASystemNotificationOncePerWindow()
    {
        var (vm, sent) = Watched();
        vm.CheckQuota("claude", "", null, Limits(97, null));
        vm.CheckQuota("claude", "", null, Limits(98, null));
        Assert.StartsWith("claude, 5 h: 97 % använt", Assert.Single(sent));
    }

    [Fact]
    public void RecoveryNotificationFollowsAWarningOnlyAndOnlyOnce()
    {
        var (vm, sent) = Watched();
        vm.CheckQuota("claude", "", null, Limits(30, null));
        Assert.Empty(sent);
        vm.CheckQuota("claude", "", null, Limits(97, null));
        vm.CheckQuota("claude", "", null, Limits(20, null));
        vm.CheckQuota("claude", "", null, Limits(20, null));
        Assert.Equal(2, sent.Count);
        Assert.Equal("Nu har din claude fått fler tokens: 5 h, 20 % använt", sent[1]);
    }

    [Fact]
    public void AgentsNoTabUsesAndTheSettingOffStaySilent()
    {
        var (vm, sent) = Watched();
        vm.CheckQuota("codex", "", null, Limits(97, null)); // no codex tab
        vm.CheckQuota("codex", "", null, Limits(10, null));
        Assert.Empty(sent);
        var (off, offSent) = Watched(quotaWarn: false);
        off.CheckQuota("claude", "", null, Limits(97, null));
        off.CheckQuota("claude", "", null, Limits(10, null));
        Assert.Empty(offSent);
    }

    [Theory]
    [InlineData("sv", "claude (Privat), 5 h: 97 % använt, återställs om 1 h 40 min (11:40)", "codex, Vecka: 97 % använt, återställs ")]
    [InlineData("en", "claude (Privat), 5 h: 97% used, resets in 1h 40m (11:40)", "codex, Week: 97% used, resets ")]
    public void TextNamesAgentAccountWindowRemainingAndReset(string language, string expected, string noAccountStart)
    {
        var previous = Loc.Language;
        Loc.Use(language);
        try
        {
            var clock = HumanTime.Clock(Now.AddMinutes(100)); // the machine's zone decides the clock, not the test
            var text = new QuotaWarning("claude", "Privat", "5 h", 3, Now.AddMinutes(100)).Text(Now);
            Assert.Equal(expected, text.Replace(clock, "11:40"));
            Assert.StartsWith(noAccountStart, new QuotaWarning("codex", null, Loc.Get("account.limit.week"), 3, Now.AddDays(3)).Text(Now));
        }
        finally { Loc.Use(previous); }
    }

    [Fact]
    public void NoticesReplaceTheSameWindowAndStayFew()
    {
        var n = new QuotaNotices();
        n.Show(new QuotaWarning("claude", null, "5 h", 3, Now.AddHours(1)), Now);
        n.Show(new QuotaWarning("claude", null, "5 h", 2, Now.AddHours(1)), Now);
        Assert.Single(n.Items);
        Assert.Contains("98 % använt", n.Items[0].Text);
        for (var i = 0; i < 6; i++) n.Show(new QuotaWarning("agent" + i, null, "5 h", 1, Now.AddHours(1)), Now);
        Assert.Equal(QuotaNotices.Max, n.Items.Count);
        n.Close(n.Items[0]);
        Assert.Equal(QuotaNotices.Max - 1, n.Items.Count);
    }

    [Fact]
    public void SettingIsOnByDefaultWithFivePercentAndRoundTrips()
    {
        var cfg = new AppConfig();
        Assert.True(cfg.QuotaWarn);
        Assert.Equal(5, cfg.QuotaWarnPercent);
        var old = JsonSerializer.Deserialize("{\"AutoUpdateClis\": false}", ConfigJsonContext.Default.AppConfig)!;
        Assert.True(old.QuotaWarn);
        Assert.Equal(5, old.QuotaWarnPercent);
        var json = JsonSerializer.Serialize(new AppConfig { QuotaWarn = false, QuotaWarnPercent = 12 }, ConfigJsonContext.Default.AppConfig);
        var back = JsonSerializer.Deserialize(json, ConfigJsonContext.Default.AppConfig)!;
        Assert.Equal((false, 12), (back.QuotaWarn, back.QuotaWarnPercent));
    }

    [Fact]
    public void SettingsBoxClampsAndKeepsAValueWhenEmptied()
    {
        var cfg = new AppConfig();
        var vm = new MainViewModel(cfg);
        vm.QuotaWarnUsedPercent = 0;
        Assert.Equal(QuotaWarnings.MinUsedPercent, cfg.QuotaWarnUsedPercent);
        vm.QuotaWarnUsedPercent = 80;
        vm.QuotaWarnUsedPercent = null;
        Assert.Equal(80, cfg.QuotaWarnUsedPercent);
        vm.QuotaWarnUsedPercent = 500;
        Assert.Equal(QuotaWarnings.MaxUsedPercent, cfg.QuotaWarnUsedPercent);
    }

    /// <summary>#369: the thresholds are used shares now; a saved "warn at 20 % left" reads as 80 % used and fires at the same point.</summary>
    [Fact]
    public void ASavedRemainingThresholdMigratesToTheSameUsedThreshold()
    {
        var old = JsonSerializer.Deserialize("{\"QuotaWarnPercent\": 20, \"QuotaSaveNoticePercent\": 1}", ConfigJsonContext.Default.AppConfig)!;
        Assert.Null(old.QuotaWarnUsedPercent);
        Assert.Equal(80, old.QuotaWarnUsed());
        Assert.Equal(99, old.QuotaSaveNoticeUsed());
        Assert.Equal(20, QuotaWarnings.RemainingThreshold(old.QuotaWarnUsed()));
        Assert.Equal(80, new MainViewModel(old).QuotaWarnUsedPercent);
        // A config without either value gets the old defaults, 5 % left = 95 % used and 1 % left = 99 % used.
        var fresh = new AppConfig();
        Assert.Equal((95, 99), (fresh.QuotaWarnUsed(), fresh.QuotaSaveNoticeUsed()));

        // Same point as before: 21 % left (79 % used) is quiet, 19 % left (81 % used) warns, and the text says "använt".
        var now = DateTimeOffset.UtcNow;
        var warnings = new QuotaWarnings();
        var week = (double used) => new AccountLimits(null, new LimitWindow(used, now.AddDays(1), 10080), null, now);
        Assert.Empty(warnings.Update("claude", "k", null, week(79), now, QuotaWarnings.RemainingThreshold(old.QuotaWarnUsed())));
        var warned = Assert.Single(warnings.Update("claude", "k", null, week(81), now, QuotaWarnings.RemainingThreshold(old.QuotaWarnUsed())));
        Assert.Contains("81 % använt", warned.Text(now).Replace("\u00a0", " "));

        // Choosing a value saves the new property and wins over the old one.
        var vm = new MainViewModel(old) { QuotaWarnUsedPercent = 90 };
        Assert.Equal(90, old.QuotaWarnUsed());
        var back = JsonSerializer.Deserialize(JsonSerializer.Serialize(old, ConfigJsonContext.Default.AppConfig), ConfigJsonContext.Default.AppConfig)!;
        Assert.Equal(90, back.QuotaWarnUsed());
    }

    [Fact]
    public void ConfigMergeTakesAnotherInstancesChange()
    {
        var baseline = new AppConfig();
        var mine = ConfigStore.Copy(baseline);
        var disk = ConfigStore.Copy(baseline);
        disk.QuotaWarn = false;
        disk.QuotaWarnPercent = 9;
        Assert.True(ConfigMerge.TakeOthers(mine, baseline, disk));
        Assert.Equal((false, 9), (mine.QuotaWarn, mine.QuotaWarnPercent));
    }

    [Fact]
    public async Task ReadingBelowTheThresholdShowsOneNoticeAndTheSettingSilencesIt()
    {
        var cfg = new AppConfig
        {
            Accounts = [new() { Id = "c-work", Agent = "claude", Name = "Jobb", Directory = "~/.claude-work" }],
            Tabs = [new() { Name = "A", Directory = "/srv/a", Llm = "claude" }],
        };
        var vm = new MainViewModel(cfg);
        Run(vm.Tabs[0]);
        vm.LimitsClock = () => Now;
        vm.AccountLimitsEnabled = true;
        var used = 97.0;
        vm.ReadAccountLimits = (_, _, dir) => Task.FromResult(dir is null ? Limits(used, null) : AccountLimits.Unknown);
        var accounts = vm.AccountsEditor("claude")!;
        await accounts.RefreshLimitsAsync();
        Dispatcher.UIThread.RunJobs();
        var notice = Assert.Single(vm.Quota.Items);
        Assert.Contains("(Standard)", notice.Text);
        Assert.Contains("97 % använt", notice.Text);
        await accounts.RefreshLimitsAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.Single(vm.Quota.Items); // same window: no second warning
        vm.Quota.Close(notice);
        await accounts.RefreshLimitsAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(vm.Quota.Items); // closed stays closed until the window resets or rises

        vm.QuotaWarn = false;
        used = 40; await accounts.RefreshLimitsAsync();
        used = 99; await accounts.RefreshLimitsAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(vm.Quota.Items);
    }

    [Fact]
    public void AbsentFiveHourWindowNeverWarnsAndTheWeekStillDoes()
    {
        var q = new QuotaWarnings();
        var weekly = new AccountLimits(null, new LimitWindow(97, Now.AddDays(3), 10080), null, Now) { SessionAbsent = true };
        var w = Assert.Single(Read(q, weekly));
        Assert.Equal("Vecka", w.Window);
    }

    [Fact]
    public async Task OnlyAgentsAndAccountsARunningTabUsesWarn()
    {
        // #238: an agent or account no tab has chosen is still read for the Agent list (#214) but never warns.
        var cfg = new AppConfig
        {
            Accounts = [new() { Id = "c-work", Agent = "claude", Name = "Jobb", Directory = "~/.claude-work" }],
            Tabs = [new() { Name = "A", Directory = "/srv/a", Llm = "aider" }],
        };
        var vm = new MainViewModel(cfg);
        vm.LimitsClock = () => Now;
        vm.AccountLimitsEnabled = true;
        vm.ReadAccountLimits = (_, _, _) => Task.FromResult(Limits(98, null));
        var accounts = vm.AccountsEditor("claude")!;
        await accounts.RefreshLimitsAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(vm.Quota.Items);

        // Choosing claude with the work account is not enough (#541).
        vm.Tabs[0].Llm = "claude";
        vm.Tabs[0].Account = "c-work";
        await accounts.RefreshLimitsAsync();
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(vm.Quota.Items);

        // Started, it warns for that account only, at the next reading.
        Run(vm.Tabs[0]);
        await accounts.RefreshLimitsAsync();
        Dispatcher.UIThread.RunJobs();
        var notice = Assert.Single(vm.Quota.Items);
        Assert.Contains("(Jobb)", notice.Text);
    }

    /// <summary>#541: no bar, notification or sound for a tab that does not run; the warning waits for it and follows it.</summary>
    [Fact]
    public void TheWarningFollowsTheRunningTabs()
    {
        var (vm, sent) = Watched();
        var tab = vm.Tabs[0];
        tab.SetState(TabState.CliExited, 0);
        vm.CheckQuota("claude", "", null, Limits(97, null));
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(sent);
        Assert.Empty(vm.Quota.Items);

        Run(tab);
        vm.CheckQuota("claude", "", null, Limits(97, null));
        Dispatcher.UIThread.RunJobs();
        Assert.Single(sent);
        var notice = Assert.Single(vm.Quota.Items);
        Assert.True(notice.IsShown);

        // Stopped: the bar goes. Started again in the same window: it is back, without a second notification.
        tab.SetState(TabState.Closed, null);
        Assert.False(notice.IsShown);
        Run(tab);
        Assert.True(notice.IsShown);
        vm.CheckQuota("claude", "", null, Limits(98, null));
        Dispatcher.UIThread.RunJobs();
        Assert.Single(sent);
        Assert.Same(notice, Assert.Single(vm.Quota.Items));

        // Another agent chosen but not restarted: what runs still counts, not what is chosen.
        tab.Llm = "codex";
        Assert.True(notice.IsShown);
        vm.CheckQuota("codex", "", null, Limits(99, null));
        Dispatcher.UIThread.RunJobs();
        Assert.Single(sent);

        // Closed by the user: it stays closed when the tab starts again.
        vm.Quota.Close(notice);
        tab.SetState(TabState.Closed, null);
        tab.Llm = "claude";
        Run(tab);
        vm.CheckQuota("claude", "", null, Limits(98, null));
        Dispatcher.UIThread.RunJobs();
        Assert.Empty(vm.Quota.Items);

        vm.Tabs.Clear();
        vm.CheckQuota("claude", "", null, Limits(99, 99));
        Dispatcher.UIThread.RunJobs();
        Assert.Single(sent);
        Assert.Empty(vm.Quota.Items);
    }
}
