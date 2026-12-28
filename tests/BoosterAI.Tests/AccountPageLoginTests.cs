using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#785: logging in again from the usage page that a gauge box on the start page opens.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class AccountPageLoginTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-page-login").FullName;
    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static MainViewModel Codex(Func<CodexAppRead> read, Func<DateTimeOffset> clock, params AgentAccount[] accounts)
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [], Accounts = [.. accounts] })
        { AccountLimitsEnabled = true, CodexResetsEnabled = true, LimitsClock = clock, LoginPoll = TimeSpan.FromMilliseconds(10) };
        vm.ReadAccountLimits = (_, _, _) => Task.FromResult(AccountLimits.Unknown);
        vm.ReadCodexResets = (_, _) => Task.FromResult(read());
        vm.CheckAccountLogin = (_, _, _) => Task.FromResult(new AccountLoginStatus(LoginState.LoggedIn, "namn@example.com"));
        return vm;
    }

    private static readonly CodexAppRead Expired = new(null) { Status = QuotaReadStatus.Authentication };
    private static AccountStatisticsViewModel Page(MainViewModel vm, string agent, string key = "") => vm.AccountStatistics(new ModelGaugeBox(agent, key, "", []), sample: true);

    [Fact]
    public async Task AnExpiredLoginIsSaidUntilALoginHasReadTheAccountAgain()
    {
        var now = DateTimeOffset.UtcNow;
        var answer = Expired;
        using var vm = Codex(() => answer, () => now);
        await vm.AccountsEditor("codex")!.RefreshResetsAsync(force: true);
        var page = Page(vm, "codex");
        page.FollowLogin();
        Assert.True(page.NeedsLogin);
        Assert.Equal(Loc.Get("stats.login.expired"), page.LoginMessage);
        Assert.True(page.LoginWarns);

        // A login that did not finish says so and still asks for one.
        var marker = Path.Combine(_root, "a.done");
        File.WriteAllText(marker, "1");
        await vm.WatchLoginAsync("codex", "Standard", null, marker);
        Assert.StartsWith(Loc.Format("account.login.result.failed", "Standard", "codex", 1), page.LoginMessage);
        Assert.EndsWith(Loc.Get("stats.login.expired"), page.LoginMessage);

        var raised = new List<string?>();
        page.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        answer = new CodexAppRead(null) { Status = QuotaReadStatus.Current, QuotaLimits = new(null, new(48, now.AddDays(3), 10080), null, null) };
        File.WriteAllText(marker, "0");
        await vm.WatchLoginAsync("codex", "Standard", null, marker);
        Assert.False(page.NeedsLogin);
        Assert.False(page.LoginWarns);
        Assert.Contains("namn@example.com", page.LoginMessage);
        Assert.Contains(nameof(page.Quota), raised);
        page.StopFollowingLogin();

        // The next visit does not repeat it.
        var next = Page(vm, "codex");
        next.FollowLogin();
        Assert.False(next.HasLoginMessage);
        next.StopFollowingLogin();
    }

    [Fact]
    public void TheLoginIsForTheShownAccountAndAgent()
    {
        var work = new AgentAccount { Id = "w", Agent = "codex", Name = "Sidjobb-785", Directory = "~/.codex-785" };
        using var vm = Codex(() => Expired, () => DateTimeOffset.UtcNow, work);
        var page = Page(vm, "codex", work.Directory);
        page.Login();
        var script = Assert.Single(TestTerminal.For(Loc.Format("account.login.tab", "Sidjobb-785"))).Tabs.Single().Script!;
        Assert.Contains("CODEX_HOME=", script);
        Assert.Contains(".codex-785", script);
        Assert.Contains("codex login", script);
        Assert.Equal(Loc.Format("account.login.started", "Sidjobb-785", "codex login"), page.LoginMessage);
        // Another account's page does not show it.
        Assert.False(Page(vm, "codex").HasLoginMessage);
    }

    [Fact]
    public void AStartThatFailsIsSaidOnThePage()
    {
        var name = TestTerminal.FailPrefix + "785";
        using var vm = Codex(() => Expired, () => DateTimeOffset.UtcNow);
        // The tab's name starts with the localized "Login", so an invalid directory stands in for a start that fails.
        var bad = new AgentAccount { Id = "x", Agent = "codex", Name = name, Directory = "not a directory" };
        vm.LoginAccount(bad);
        Assert.True(vm.LoginNoticeOf("codex", bad.Directory) is { Failed: true, Running: false, Text.Length: > 0 });
    }

    [Fact]
    public async Task AgyLogsInWithItsOwnCommandAndIsReadAtOnce()
    {
        var script = Accounts.DefaultLoginScript("agy", "Standard");
        Assert.StartsWith("cd ~ && ", script);
        Assert.Contains("agy login", script);
        Assert.DoesNotContain("unset", script);
        Assert.DoesNotContain(';', script);

        var now = DateTimeOffset.UtcNow;
        var answer = AccountLimits.Unknown with { RefreshStatus = QuotaReadStatus.Unavailable };
        using var vm = new MainViewModel(new AppConfig { Tabs = [] })
        { AccountLimitsEnabled = true, AgyQuotaEnabled = true, LimitsClock = () => now, LoginPoll = TimeSpan.FromMilliseconds(10) };
        vm.ReadAgyQuota = _ => Task.FromResult(answer);
        await vm.RefreshAgyQuotaAsync();
        var page = Page(vm, "agy");
        Assert.True(page.CanLogin);
        Assert.True(page.NeedsLogin);
        answer = new AccountLimits(null, new(20, now.AddDays(2), 10080), null, now) { RefreshStatus = QuotaReadStatus.Current };
        var marker = Path.Combine(_root, "agy.done");
        File.WriteAllText(marker, "0");
        await vm.WatchLoginAsync("agy", "Standard", null, marker);
        Assert.False(page.NeedsLogin);
        Assert.Contains(Loc.Get("account.status.in"), page.LoginMessage);
    }

    [Fact]
    public void ThePageHasTheButtonAndStopsFollowingWhenItCloses() => UiSession.Run(() =>
    {
        Loc.Use("en");
        using var vm = new MainViewModel(new AppConfig { Tabs = [] }) { LimitsClock = () => new(2026, 12, 10, 14, 0, 0, TimeSpan.Zero) };
        vm.ShowSampleOldLimits();
        var window = new MainWindow(vm) { Width = 1200, Height = 820 };
        window.Show();
        try
        {
            window.OpenAccountStatistics(vm.ModelGaugeItems.First(c => c.Agent == "codex"), sample: true);
            Dispatcher.UIThread.RunJobs();
            var page = window.GetVisualDescendants().OfType<AccountStatisticsView>().Single();
            var button = page.FindControl<Button>("LoginButton")!;
            Assert.True(button.IsEffectivelyVisible);
            Assert.True(button.Classes.Contains("primary"));
            Assert.Equal("Log in again", button.Content);
            Assert.StartsWith("Log in again: codex", AutomationProperties.GetName(button));
            Assert.True(page.FindControl<Border>("LoginSection")!.IsEffectivelyVisible);
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Contains("codex login", ((AccountStatisticsViewModel)page.DataContext!).LoginMessage);

            // An account with current levels: the quiet button and no message.
            window.OpenAccountStatistics(vm.ModelGaugeItems.First(c => c.Agent == "claude"), sample: true);
            Dispatcher.UIThread.RunJobs();
            Assert.True(button.IsEffectivelyVisible);
            Assert.True(button.Classes.Contains("secondary"));
            Assert.False(button.Classes.Contains("primary"));
            Assert.False(page.FindControl<Border>("LoginSection")!.IsVisible);
            Assert.True(vm.FollowsLogin);
            window.CloseAccountStatistics();
            Assert.False(vm.FollowsLogin);
        }
        finally { window.Close(); }
    });
}
