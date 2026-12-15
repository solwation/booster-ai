using Avalonia.Controls;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>Exiting BoosterAI with tabs open (#393): the question, its three choices and what each one does.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class ExitTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-exit-" + Guid.NewGuid().ToString("N"));
    private readonly bool _supported = TerminalHider.Supported;

    public ExitTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        TerminalHider.Supported = true;
    }

    public void Dispose()
    {
        TerminalHider.Supported = _supported;
        TestFolder.Delete(_root);
    }

    /// <summary>Two running tabs in one session window, as a Start leaves them; nothing runs for real.</summary>
    private (MainViewModel Vm, List<string> Calls) Running()
    {
        var vm = new MainViewModel(new AppConfig
        {
            Notifications = false,
            Tabs = [new() { Name = "Atlas", Directory = "~/atlas", Llm = "claude", Enabled = true }, new() { Name = "Boreal", Directory = "~/boreal", Llm = Catalog.ShellOnly, Enabled = true }],
        });
        var session = new TabSession(Path.Combine(_root, "sessions"), new DateTime(2026, 12, 7, 9, 0, 0));
        foreach (var (tab, i) in vm.Tabs.Select((t, i) => (t, i)))
        {
            tab.Session = session;
            tab.Track = new TabTrack("lib", session.Directory, "tab" + (i + 1));
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.SetState(TabState.Running, null);
        }
        var calls = new List<string>();
        var open = true;
        vm.TerminalHider.Find = name => open && name == session.WindowName ? 5 : 0;
        vm.TerminalHider.IsVisible = _ => false;
        vm.TerminalHider.Show = h => calls.Add("show " + h);
        vm.TerminalHider.Hide = h => calls.Add("hide " + h);
        vm.TerminalHider.Close = h => { calls.Add("close " + h); open = false; };
        vm.TerminalHider.CloseEvery = TimeSpan.FromMilliseconds(5);
        vm.ExitWindowGrace = TimeSpan.FromMilliseconds(30);
        return (vm, calls);
    }

    private static Task<ChoiceAnswer> Answer(ChoiceAnswer answer, List<ChoiceQuestion> asked, ChoiceQuestion question)
    {
        asked.Add(question);
        return Task.FromResult(answer);
    }

    [Fact]
    public void TheQuestionOffersMinimizeAsTheDefaultThenQuitAndCancel()
    {
        var q = ChoiceQuestion.Exit();
        Assert.Equal(Loc.Get("exit.question"), q.Heading);
        Assert.Equal(Loc.Get("exit.body"), q.Body);
        Assert.Equal(Loc.Get("exit.minimize"), q.Confirm); // the primary button, and the default
        Assert.True(q.ConfirmIsDefault);
        Assert.Equal(Loc.Get("exit.quit"), q.Alternative);
        Assert.Equal(Loc.Get("cancel"), q.Cancel);
    }

    [Fact]
    public void TheSwedishQuestionSaysTheAgentsStopWorking()
    {
        var sv = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "..", "..", "..", "..", "..",
            "src", "BoosterAI", "Resources", "Strings.sv.json"))).RootElement;
        Assert.Equal("Vill du verkligen avsluta?", sv.GetProperty("exit.question").GetString());
        Assert.StartsWith("Dina agenter slutar då att arbeta.", sv.GetProperty("exit.body").GetString());
        Assert.Equal("Minimera till meddelandefältet", sv.GetProperty("exit.minimize").GetString());
        Assert.Equal("Avsluta", sv.GetProperty("exit.quit").GetString());
        Assert.Equal("Visa WSL-fönstret bakom BoosterAI", sv.GetProperty("settings.showWsl").GetString());
        Assert.False(sv.TryGetProperty("hideWsl.button", out _));
    }

    [Fact]
    public async Task WithoutOpenTabsExitIsImmediateAndAsksNothing()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Enabled = true }] });
        var asked = new List<ChoiceQuestion>();
        Assert.False(vm.AsksBeforeExit);
        Assert.Equal(ExitOutcome.Exit, await vm.RequestExitAsync(q => Answer(ChoiceAnswer.Cancel, asked, q), _ => throw new InvalidOperationException("no close")));
        Assert.Empty(asked);
    }

    [Fact]
    public async Task OnLinuxTheTabsKeepRunningInTheirOwnTerminalSoNothingIsAsked()
    {
        var (vm, _) = Running();
        TerminalHider.Supported = false;
        Assert.False(vm.AsksBeforeExit);
        Assert.Equal(ExitOutcome.Exit, await vm.RequestExitAsync(_ => throw new InvalidOperationException("no question"), _ => throw new InvalidOperationException("no close")));
    }

    [Fact]
    public async Task OnLinuxWithTheTerminalWindowOnTheTabsKeepRunningThereSoNothingIsAsked()
    {
        if (OperatingSystem.IsWindows()) return;
        var (vm, _) = Running();
        Assert.True(vm.AsksBeforeExit); // #566: hidden by default, the tabs run without a window
        vm.ShowWsl = true;
        Assert.False(vm.AsksBeforeExit);
        Assert.Equal(ExitOutcome.Exit, await vm.RequestExitAsync(_ => throw new InvalidOperationException("no question"), _ => throw new InvalidOperationException("no close")));
    }

    [Theory]
    [InlineData(ChoiceAnswer.Confirm, ExitOutcome.Minimize)]
    [InlineData(ChoiceAnswer.Cancel, ExitOutcome.Stay)]
    public async Task MinimizeAndCancelLeaveTheTabsAndTheirWindowAlone(ChoiceAnswer answer, ExitOutcome expected)
    {
        var (vm, calls) = Running();
        var asked = new List<ChoiceQuestion>();
        Assert.True(vm.AsksBeforeExit);
        Assert.Equal(expected, await vm.RequestExitAsync(q => Answer(answer, asked, q), _ => throw new InvalidOperationException("no close")));
        Assert.Equal(Loc.Get("exit.question"), Assert.Single(asked).Heading);
        Assert.Null(vm.ClosingAll);
        Assert.Empty(calls);
        Assert.All(vm.Tabs, t => Assert.True(t.IsRunning));
    }

    [Fact]
    public async Task QuitClosesEveryTabThroughCloseAllThenTheirWindowAndNeverShowsIt()
    {
        var (vm, calls) = Running();
        CloseAllOperation? closing = null;
        var outcome = await vm.RequestExitAsync(q => Task.FromResult(ChoiceAnswer.Alternative), operation =>
        {
            closing = operation;
            operation.ShowSample(); // started, without process control
            foreach (var t in operation.Tabs) t.Phase = ClosePhase.Closed;
            operation.Cancel(); // ends it as the last closed tab does: not active any more
            return Task.CompletedTask;
        });
        Assert.Equal(ExitOutcome.Exit, outcome);
        Assert.NotNull(closing);
        Assert.Equal(["Atlas", "Boreal"], closing!.Tabs.Select(t => t.Name));
        Assert.Equal(["close 5"], calls); // the hidden window that was still there is closed, never shown
    }

    [Fact]
    public async Task ACancelledOrUnfinishedCloseKeepsBoosterAIOpenWithItsWindowHidden()
    {
        var (vm, calls) = Running();
        var outcome = await vm.RequestExitAsync(q => Task.FromResult(ChoiceAnswer.Alternative), operation =>
        {
            operation.ShowSample(); // one tab saving, one failed
            operation.Cancel(); // Cancel in the progress dialog
            return Task.CompletedTask;
        });
        Assert.Equal(ExitOutcome.Stay, outcome);
        Assert.Empty(calls);
    }

    [Theory]
    [InlineData(WindowCloseReason.WindowClosing, false, false, true)] // the close button or Alt+F4
    [InlineData(WindowCloseReason.WindowClosing, true, false, false)] // After Start's Close
    [InlineData(WindowCloseReason.ApplicationShutdown, true, false, false)] // an update restart's Shutdown
    [InlineData(WindowCloseReason.OSShutdown, false, false, false)]
    [InlineData(WindowCloseReason.WindowClosing, false, true, false)] // already confirmed
    public void OnlyTheUsersOwnCloseAsks(WindowCloseReason reason, bool programmatic, bool quit, bool expected) =>
        Assert.Equal(expected, TrayPolicy.AsksOnClose(reason, programmatic, quit));
}
