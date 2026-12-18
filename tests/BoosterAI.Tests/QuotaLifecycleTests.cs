using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

[Collection(ConfigFileCollection.Name)]
public sealed class QuotaLifecycleTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2026, 12, 12, 12, 0, 0, TimeSpan.Zero);
    private readonly string _root = Directory.CreateTempSubdirectory("bs-quota-lifecycle").FullName;
    private readonly string _language = Loc.Language;
    private const string Distro = "private-wsl", Account = "/home/private/account", Launch = "/tmp/private session/tab1";

    private string JournalPath => Path.Combine(_root, QuotaLifecycleStore.DirectoryName);
    private QuotaLifecycleStore Open() => new(JournalPath);

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private QuotaJournal[] Journals() => Directory.GetFiles(JournalPath, "*.json").Select(path =>
        System.Text.Json.JsonSerializer.Deserialize(File.ReadAllBytes(path), QuotaLifecycleJson.Default.QuotaJournal)!).ToArray();

    private QuotaEvent[] Events() => Assert.Single(Journals()).Events;

    private static AccountLimits Reading(DateTimeOffset at, double session, double week, DateTimeOffset? reset = null) =>
        new(new LimitWindow(session, reset), new LimitWindow(week, at.AddDays(1)), null, at);

    [Fact]
    public void AWarningAloneDoesNotPauseAndItsIdentitySurvivesAStoreRestart()
    {
        var reset = Now.AddHours(1);
        var warn = Assert.IsType<QuotaEvent>(Open().Warn(Distro, "claude", Account, Launch, false, QuotaScope.Session, reset, Now));
        Assert.Null(Open().Warn(Distro, "claude", Account, Launch, false, QuotaScope.Session, reset.AddMinutes(2), Now.AddMinutes(2)));
        Open().Observe(Distro, "claude", Account, [(Launch, false)], Reading(Now.AddMinutes(2), 99, 60, reset), Now.AddMinutes(2));

        Assert.Equal(warn, Assert.Single(Events()));
        Assert.Equal("quota-warning", warn.Kind);
        Assert.Equal(reset, warn.ResetAt);
        Assert.Equal(TimeSpan.Zero, warn.At.Offset);
        var json = File.ReadAllText(Assert.Single(Directory.GetFiles(JournalPath, "*.json")));
        foreach (var secret in new[] { Distro, Account, Launch }) Assert.DoesNotContain(secret, json);
    }

    [Fact]
    public void AStoppedLaunchRecoversOnlyAfterBothBlockingWindowsAreVerified()
    {
        var reset = Now.AddHours(1);
        var blocked = Reading(Now, 100, 100, reset);
        Open().Observe(Distro, "claude", Account, [(Launch, false)], blocked, Now);
        var pause = Assert.Single(Events());
        Assert.Equal("quota-paused", pause.Kind);
        Assert.True(Open().HasPending);

        // Window expiry, repeated telemetry, a partial read and a different account/distro are not recovery.
        var after = Now.AddHours(2);
        Open().Observe(Distro, "claude", Account, [], blocked, after);
        Open().Observe(Distro, "claude", Account, [], Reading(after, 5, 0) with { Week = null }, after);
        Open().Observe(Distro, "claude", "other", [], Reading(after, 5, 2), after);
        Open().Observe("other-distro", "claude", Account, [], Reading(after, 5, 2), after);
        Assert.Equal(pause, Assert.Single(Events()));

        var later = after.AddMinutes(1);
        var recovered = Reading(later, 5, 12, later.AddHours(4));
        Open().Observe(Distro, "claude", Account, [], recovered, later);
        Open().Observe(Distro, "claude", Account, [], recovered, later.AddMinutes(1));
        Open().Observe(Distro, "claude", Account, [(Launch, false)], blocked, later);
        var restored = Assert.Single(Events(), evt => evt.Kind == "quota-restored");
        Assert.Equal(pause.Session, restored.Session);
        Assert.NotEqual(pause.Id, restored.Id);
        Assert.Equal(later, restored.At);
        Assert.Equal(2, Events().Length);
        Assert.False(Open().HasPending);
    }

    [Fact]
    public void CodexNeedsExplicitCapacityAndDoesNotPauseAnAccountTheProviderAllows()
    {
        var blocked = Reading(Now, 100, 50);
        Open().Observe(Distro, "codex", Account, [(Launch, false)], blocked, Now, accountBlocked: false);
        Assert.False(Directory.Exists(JournalPath));
        Open().Observe(Distro, "codex", Account, [(Launch, false)], blocked, Now, accountBlocked: true);
        Assert.Null(Assert.Single(Events()).ResetAt);
        var after = Now.AddMinutes(1);
        Open().Observe(Distro, "codex", Account, [], Reading(after, 1, 2), after);
        Assert.Single(Events());
        var later = after.AddMinutes(1);
        Open().Observe(Distro, "codex", Account, [], blocked with { At = later }, later, accountBlocked: false);
        Assert.Equal(new[] { "quota-paused", "quota-restored" }, Events().Select(e => e.Kind));
    }

    [Fact]
    public void FreshCreditsCanRestoreUsableCapacityButCachedCreditsCannot()
    {
        var blocked = Reading(Now, 100, 40);
        Open().Observe(Distro, "claude", Account, [(Launch, false)], blocked, Now);
        var newCredits = blocked with { Credits = new LimitCredits(true, false, null), At = Now.AddMinutes(1) };
        Open().Observe(Distro, "claude", Account, [], newCredits, Now.AddMinutes(1), creditsVerified: false);
        Assert.Single(Events());
        Open().Observe(Distro, "claude", Account, [], newCredits with { At = Now.AddMinutes(2) }, Now.AddMinutes(2));
        Assert.Equal(new[] { "quota-paused", "quota-restored" }, Events().Select(e => e.Kind));
    }

    [Fact]
    public void OnlyTheFableLaunchPausesAndAbsenceOfAFableReadingCannotRestoreIt()
    {
        var scoped = Reading(Now, 10, 20) with { Fable = new LimitWindow(100, null) };
        Open().Observe(Distro, "claude", Account, [(Launch, true), ("other-model", false)], scoped, Now);
        var paused = Assert.Single(Events());
        Assert.Null(paused.ResetAt);
        var later = Now.AddMinutes(1);
        Open().Observe(Distro, "claude", Account, [], Reading(later, 2, 3), later);
        Assert.Single(Events());
        Open().Observe(Distro, "claude", Account, [], Reading(later, 2, 3) with { Fable = new LimitWindow(12, null) }, later);
        Assert.Equal("quota-restored", Events()[1].Kind);
    }

    [Fact]
    public void ProviderReadingWarnsTheAgentAndRestoresTheOriginalSessionAfterTheTabIsGone()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        UiSession.Run(() =>
        {
            Loc.Use("en");
            var now = Now;
            using (var vm = new MainViewModel(new AppConfig
            {
                QuotaWarn = false, Notifications = false, Tabs = [new TabConfig { Name = "Private Tab", Llm = "agy" }]
            }) { AccountLimitsEnabled = true, LimitsClock = () => now, SaveNoticeClock = () => now })
            {
                var tab = Assert.Single(vm.Tabs);
                var session = new TabSession(Path.Combine(_root, "sessions"), DateTime.Now);
                tab.Session = session;
                tab.Track = session.NewTrack(statusChannel: true);
                tab.LaunchedAs = tab.ToConfig(forLaunch: true);
                tab.SetState(TabState.Running, null, activity: Activity.Working);
                tab.RefreshInputState(new TabLog(123, 1, true, null, false) { CliStartAt = now.AddMinutes(-1).ToUnixTimeMilliseconds() }, null);

                vm.CheckQuota("agy", "", null, Reading(now, 99.5, 30, Now.AddHours(1)));
                Dispatcher.UIThread.RunJobs();
                var warning = Assert.Single(Events());
                var notice = File.ReadAllText(Path.Combine(session.Directory, TabChannel.NoticeFile(tab.TrackId!)));
                Assert.Contains("checkpoint your work", notice);
                Assert.Contains(warning.Session, notice);
                Assert.Contains(warning.Id, notice);

                now = now.AddMinutes(1);
                vm.CheckQuota("agy", "", null, Reading(now, 100, 30, Now.AddHours(1)));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(new[] { "quota-warning", "quota-paused" }, Events().Select(evt => evt.Kind));
            }
            // No selected account, active tab or leftover notice is needed to verify recovery.
            now = now.AddHours(2);
            using var reopened = new MainViewModel(new AppConfig { Tabs = [] })
                { AccountLimitsEnabled = true, LimitsClock = () => now };
            reopened.CheckQuota("agy", "", null, Reading(now, 2, 32, now.AddHours(4)));
            Dispatcher.UIThread.RunJobs();
            var events = Events();
            Assert.Equal(new[] { "quota-warning", "quota-paused", "quota-restored" }, events.Select(evt => evt.Kind));
            Assert.Single(events.Select(evt => evt.Session).Distinct());
        });
    }

    [Fact]
    public async Task BackgroundPollingAfterRestartOnlyReadsTheConfiguredAccountWithAPendingPause()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        const string work = "~/.codex-work";
        Open().Observe("Ubuntu", "codex", work, [(Launch, false)], Reading(Now, 100, 40), Now, accountBlocked: true);
        var after = Now.AddHours(1);
        var accountReads = new List<string?>();
        var liveReads = new List<string?>();
        using var vm = UiSession.Run(() =>
        {
            var cfg = new AppConfig
            {
                WslDistro = "Ubuntu", Tabs = [],
                Accounts = [new AgentAccount { Id = "work", Agent = "codex", Name = "Work", Directory = work }],
            };
            return new MainViewModel(cfg)
            {
                AccountLimitsEnabled = true, CodexResetsEnabled = true, LimitsClock = () => after,
                ReadAccountLimits = (_, agent, account) =>
                {
                    Assert.Equal("codex", agent);
                    accountReads.Add(account);
                    return Task.FromResult(AccountLimits.Unknown);
                },
                ReadCodexResets = (_, account) =>
                {
                    liveReads.Add(account);
                    return Task.FromResult(new CodexAppRead(null)
                    {
                        QuotaLimits = Reading(after, 5, 10), UsageBlocked = false,
                    });
                },
            };
        });
        await UiSession.RunAsync(() => vm.RefreshPendingQuotaRecoveryAsync());
        UiSession.Run(() => Dispatcher.UIThread.RunJobs());

        Assert.Equal(work, Assert.Single(accountReads));
        Assert.Equal(work, Assert.Single(liveReads));
        Assert.Equal(new[] { "quota-paused", "quota-restored" }, Events().Select(evt => evt.Kind));
    }
}
