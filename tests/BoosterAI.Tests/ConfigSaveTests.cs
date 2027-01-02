using BoosterAI;
using Xunit;

/// <summary>Tests that point ConfigStore at their own file; ConfigStore.PathOnDisk is global, so they never run in parallel.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public class ConfigFileCollection
{
    public const string Name = "ConfigFile";
}

[Collection(ConfigFileCollection.Name)]
public class ZoomSaveTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-zoom-" + Guid.NewGuid().ToString("N"));

    public ZoomSaveTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        ConfigStore.Save(new AppConfig { Tabs = [new TabConfig { Name = "Alpha" }] });
    }

    public void Dispose() => TestFolder.Delete(_root);

    private static MainViewModel Started() => new(ConfigStore.Load());

    private static ZoomChoice Choice(MainViewModel vm, int percent) => vm.ZoomChoices.Single(c => c.Percent == percent);

    [Theory]
    [InlineData(50)]
    [InlineData(60)]
    [InlineData(70)]
    [InlineData(80)]
    public void AZoomChoiceIsSavedAtOnceAndSurvivesARestart(int percent)
    {
        var vm = Started();
        var before = TestTerminal.ZoomRequests.Count;
        vm.SelectedZoom = Choice(vm, percent);

        // No Settings close or app exit: the install script stops the app with Stop-Process -Force.
        Assert.Equal(percent, ConfigStore.Load().ZoomPercent);
        Assert.Equal(percent, Started().SelectedZoom.Percent);
        Assert.Contains((percent, false), TestTerminal.ZoomRequests.Skip(before));
    }

    [Fact]
    public void OtherSavesOfTheSameInstanceKeepTheZoom()
    {
        var vm = Started();
        vm.SelectedZoom = Choice(vm, 125);
        vm.Tabs.Add(new TabViewModel(new TabConfig { Name = "Beta" }, vm, 1));
        vm.MoveTab(0, 1);
        vm.Save();

        Assert.Equal(125, ConfigStore.Load().ZoomPercent);
        Assert.Equal(["Beta", "Alpha"], ConfigStore.Load().Tabs.Select(t => t.Name));
    }

    [Fact]
    public void AnOlderInstanceDoesNotPutBackTheOldZoom()
    {
        var tray = Started();
        var settings = Started();
        settings.SelectedZoom = Choice(settings, 80);

        // The instance in the tray still holds 0 and saves its whole config, e.g. after an update check.
        tray.Save();

        Assert.Equal(80, ConfigStore.Load().ZoomPercent);
        Assert.Equal(80, tray.SelectedZoom.Percent);
        // Its own later choice still wins.
        tray.SelectedZoom = Choice(tray, 150);
        settings.Save();
        Assert.Equal(150, ConfigStore.Load().ZoomPercent);
    }
}

public class ConfigMergeTests
{
    [Fact]
    public void EverySettingOutsideTheTabsIsTakenFromAnotherInstance()
    {
        var baseline = new AppConfig();
        var disk = new AppConfig
        {
            VoiceInputDevice = "mic-2", VoicePushToTalkKey = "F9", VoiceSpeechModel = VoiceSpeechModels.MediumId, VoiceSpeechModelChosen = true, VoiceKeepModelWarm = false, VoiceAutoRewrite = true, AssistantAgent = "codex", AssistantModel = "example", AssistantAccount = "work", AssistantEffort = "high", AssistantVoice = true, AssistantMonitor = true, AssistantMonitorLine = false, AssistantMonitorMinutes = 30, AssistantReadAloud = true, AssistantSpeechMuted = true, AssistantSpeechVolume = 175, AssistantSpeechGender = "female", AssistantSpeechLanguage = "en", AssistantSpeechSource = "system", AssistantSpeechLanguageChosen = true, VoiceRewriteContext = false, VoiceRewriteQuestions = true, VoiceAutoSubmit = true, VoiceAutoSubmitSeconds = 12,
            WslDistro = "Debian", Boost = BoostMode.Auto, BoostMinutes = 40, LinuxTerminal = "kitty", ColorTheme = "Other", Language = "en", AppTheme = "dark",
            AfterLaunch = "close", CloseButton = CloseButtonPolicy.Exit, TrayNoticeShown = true, Notifications = false, ApprovalNotifications = false, IdleNotifications = false, SoundEffects = false, QuestionSound = false, SoundVolume = 40, QuotaWarn = false, QuotaWarnPercent = 9, QuotaWarnUsedPercent = 91, QuotaSaveNotice = false, QuotaSaveNoticePercent = 3, QuotaSaveNoticeUsedPercent = 97, AgentUsageReport = false, AgentUsageReportMinutes = 45, AutoModelSwitch = true, ContextHandoff = "never", Currency = "SEK", ClaudeAdvisor = "fable", ZoomPercent = 80, MainZoomPercent = 150, MainZoomAuto = false, HideUnchecked = true, AutoRecoverWsl = true, ShowWsl = true, TerminalLayout = TerminalLayout.Grid2x2Id, TerminalPaneTabs = ["tab-a", "tab-b"], WebpageUrl = "https://example.com/", IssueflowZoom = 1.25, IssueflowPage = IssueflowSession.Dashboard + "#overview", IssueflowMaximized = true, AutoUpdateClis = false, ShowTabLogo = false, ShowModelGauges = false, ShowShortcutHints = false, TabStatusChannel = false, TabMessages = false, CheckForUpdates = false,
            AutoClearIdle = true, AutoClearMinutes = 10, AutoCompactMode = AutoCompactPolicy.Auto,
            ResourceHistoryMinutes = 30, UsageChartHours = 24, StatisticsPeriodDays = 0,
            PaneQuotaHours = 6, PaneQuotaAgent = "codex", PaneQuotaModel = "codex|", PaneQuotaTab = "tab-b", PaneQuotaFilters = true, PaneQuotaHiddenSeries = ["Week"],
            SkippedVersion = "9.9.9", LastUpdateCheck = new DateTime(2026, 10, 29, 9, 18, 39, DateTimeKind.Utc),
            LastRunVersion = "9.9.8", UpdatedFromVersion = "9.9.7",
            LastWslUpdateCheck = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc),
            WslUpdateInstalled = "2.5.0.0", WslUpdateLatest = "2.6.1.0",
            WslUpdateLater = new DateTime(2026, 12, 10, 9, 15, 0, DateTimeKind.Utc),
            AptDistro = "Example", AptStatus = "available", AptCount = 5, AptDetails = "E: example",
            LastAptCheck = new DateTime(2026, 12, 10, 9, 0, 0, DateTimeKind.Utc),
            AptRefreshed = new DateTime(2026, 12, 10, 8, 0, 0, DateTimeKind.Utc),
            AptLater = new DateTime(2026, 12, 10, 9, 15, 0, DateTimeKind.Utc),
            TerminalPaneSizes = new(TerminalLayout.Grid2x2Id, [3, 2], [4, 5]),
            IssueflowNotices = false, AssistantMonitorIssues = false,
            DismissedWslOptimization = true, ProjectSearchRoot = "/work/projects",
            AutoCompactSettings = [new AutoCompactSetting { Cli = "codex", Model = "example", Mode = "custom", CustomTokens = 64000 }],
            Accounts = [new AgentAccount { Id = "claude-work", Agent = "claude", Name = "Work", Directory = "~/.claude-work" }],
            DefaultAccountNames = new() { ["claude"] = "Privat" },
        };
        var mine = new AppConfig();

        Assert.True(ConfigMerge.TakeOthers(mine, baseline, disk));

        // A new setting must be added to ConfigMerge, or a second instance silently reverts it.
        foreach (var p in typeof(AppConfig).GetProperties().Where(p => p.Name != nameof(AppConfig.Tabs)))
        {
            Assert.NotEqual(p.GetValue(baseline), p.GetValue(disk));
            Assert.Equal(p.GetValue(disk), p.GetValue(mine));
        }
    }

    [Fact]
    public void ThisInstancesOwnChangesAndTabsAreKept()
    {
        var baseline = new AppConfig { ZoomPercent = 0, Tabs = [new TabConfig { Name = "Old" }] };
        var mine = new AppConfig { ZoomPercent = 90, Tabs = [new TabConfig { Name = "Mine" }] };
        var disk = new AppConfig { ZoomPercent = 80, Language = "en", Tabs = [new TabConfig { Name = "Theirs" }] };

        Assert.True(ConfigMerge.TakeOthers(mine, baseline, disk));

        Assert.Equal(90, mine.ZoomPercent);
        Assert.Equal("en", mine.Language);
        Assert.Equal("Mine", mine.Tabs.Single().Name);
        Assert.False(ConfigMerge.TakeOthers(mine, ConfigStore.Copy(mine), ConfigStore.Copy(mine)));
    }
}

[Collection(ConfigFileCollection.Name)]
public class ConfigSaveMergeTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-merge-" + Guid.NewGuid().ToString("N"));

    public ConfigSaveMergeTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        ConfigStore.Save(new AppConfig
        {
            Tabs =
            [
                new TabConfig { Name = "Alpha", Enabled = true },
                new TabConfig { Name = "Beta", Enabled = false },
            ],
        });
    }

    public void Dispose() => TestFolder.Delete(_root);

    [Fact]
    public void TakenOverSettingsRaisePropertyChangedAndRefreshVisibleTabs()
    {
        var mine = new MainViewModel(ConfigStore.Load());
        var other = new MainViewModel(ConfigStore.Load());

        Assert.True(mine.VoiceRewriteContext);
        Assert.False(mine.VoiceRewriteQuestions);
        Assert.False(mine.HideUnchecked);
        Assert.Equal(TerminalLayout.SingleId, mine.TerminalLayout);
        Assert.Equal(["Alpha", "Beta"], mine.VisibleTabs.Select(t => t.Name));

        var changed = new List<string?>();
        mine.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        other.VoiceRewriteContext = false;
        other.VoiceRewriteQuestions = true;
        other.HideUnchecked = true;
        other.TerminalLayout = TerminalLayout.Grid2x2Id;
        other.Save();

        mine.Save();

        Assert.False(mine.VoiceRewriteContext);
        Assert.True(mine.VoiceRewriteQuestions);
        Assert.True(mine.HideUnchecked);
        Assert.Equal(TerminalLayout.Grid2x2Id, mine.TerminalLayout);
        Assert.Contains(nameof(MainViewModel.VoiceRewriteContext), changed);
        Assert.Contains(nameof(MainViewModel.VoiceRewriteQuestions), changed);
        Assert.Contains(nameof(MainViewModel.HideUnchecked), changed);
        Assert.Contains(nameof(MainViewModel.TerminalLayout), changed);
        Assert.Contains(nameof(MainViewModel.VisibleTabs), changed);
        Assert.Equal(["Alpha"], mine.VisibleTabs.Select(t => t.Name));

        changed.Clear();
        other.HideUnchecked = false;
        mine.Save();

        Assert.False(mine.HideUnchecked);
        Assert.Contains(nameof(MainViewModel.HideUnchecked), changed);
        Assert.Contains(nameof(MainViewModel.VisibleTabs), changed);
        Assert.Equal(["Alpha", "Beta"], mine.VisibleTabs.Select(t => t.Name));
    }

    [Fact]
    public void TakenOverSettingsKeepVisibleTabsWhenHideUncheckedDidNotChange()
    {
        var mine = new MainViewModel(ConfigStore.Load());
        var other = new MainViewModel(ConfigStore.Load());
        var changed = new List<string?>();
        mine.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        other.VoiceRewriteQuestions = true;
        other.Save();

        mine.Save();

        Assert.True(mine.VoiceRewriteQuestions);
        Assert.Contains(nameof(MainViewModel.VoiceRewriteQuestions), changed);
        Assert.DoesNotContain(nameof(MainViewModel.VisibleTabs), changed);
        Assert.Equal(["Alpha", "Beta"], mine.VisibleTabs.Select(t => t.Name));
    }

    [Fact]
    public async Task TakenOverShowWslAppliesTerminalHider()
    {
        var supported = TerminalHider.Supported;
        TerminalHider.Supported = true;
        try
        {
            var mine = new MainViewModel(ConfigStore.Load());
            var other = new MainViewModel(ConfigStore.Load());
            mine.TerminalHider.Find = _ => 0;
            other.TerminalHider.Find = _ => 0;

            Assert.False(mine.ShowWsl);
            Assert.True(mine.TerminalsHidden);
            Assert.True(mine.TerminalHider.On);

            var changed = new List<string?>();
            mine.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

            other.ShowWsl = true;
            await other.HideTask;

            var before = mine.HideTask;
            mine.Save();
            Assert.NotSame(before, mine.HideTask);
            await mine.HideTask;

            Assert.True(mine.ShowWsl);
            Assert.False(mine.TerminalsHidden);
            Assert.False(mine.TerminalHider.On);
            Assert.Contains(nameof(MainViewModel.ShowWsl), changed);
            Assert.Contains(nameof(MainViewModel.TerminalsHidden), changed);

            // An unrelated taken-over setting does not re-apply TerminalHider.
            before = mine.HideTask;
            other.VoiceRewriteQuestions = true;
            other.Save();
            mine.Save();
            Assert.Same(before, mine.HideTask);
            Assert.False(mine.TerminalHider.On);

            // Toggling ShowWsl back off re-enables TerminalHider.
            changed.Clear();
            other.ShowWsl = false;
            await other.HideTask;

            before = mine.HideTask;
            mine.Save();
            Assert.NotSame(before, mine.HideTask);
            await mine.HideTask;

            Assert.False(mine.ShowWsl);
            Assert.True(mine.TerminalsHidden);
            Assert.True(mine.TerminalHider.On);
            Assert.Contains(nameof(MainViewModel.ShowWsl), changed);
            Assert.Contains(nameof(MainViewModel.TerminalsHidden), changed);
        }
        finally
        {
            TerminalHider.Supported = supported;
        }
    }
}
