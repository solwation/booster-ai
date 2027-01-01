using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>When AI monitoring runs (#666): events, the interval, the two-minute limit and no overlap, on a test clock.</summary>
public sealed class MonitorScheduleTests
{
    private static readonly DateTimeOffset T0 = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);
    private static DateTimeOffset At(double minutes) => T0.AddMinutes(minutes);

    [Fact]
    public void NothingIsDueWithoutAnEventOrAWorkingTab()
    {
        var schedule = new MonitorSchedule();
        Assert.False(schedule.Due(At(0), anyTabs: true, anyWorking: false));
        Assert.False(schedule.Due(At(60), anyTabs: true, anyWorking: false));
    }

    [Fact]
    public void AnEventRunsAtOnceAndTheNextRunWaitsTwoMinutes()
    {
        var schedule = new MonitorSchedule();
        schedule.Request();
        Assert.True(schedule.Due(At(0), true, false));
        schedule.Started(At(0));
        schedule.Finished();
        schedule.Request();
        Assert.False(schedule.Due(At(0.5), true, false));
        Assert.False(schedule.Due(At(1.99), true, false));
        Assert.True(schedule.Due(At(2), true, false));
    }

    [Fact]
    public void RunsNeverOverlapAndEventsDuringARunBecomeOneNextRun()
    {
        var schedule = new MonitorSchedule();
        schedule.Request();
        schedule.Started(At(0));
        schedule.Request(); schedule.Request(); schedule.Request();
        // Still running five minutes later: never a second run at the same time.
        Assert.False(schedule.Due(At(5), true, true));
        schedule.Finished();
        Assert.True(schedule.Due(At(5), true, true));
        schedule.Started(At(5));
        schedule.Finished();
        // The three events were one pending run, now done.
        Assert.False(schedule.Due(At(8), true, false));
    }

    [Fact]
    public void WhileATabWorksItRunsEveryIntervalAndNotWhenEverythingIsIdle()
    {
        var schedule = new MonitorSchedule();
        Assert.Equal(TimeSpan.FromMinutes(10), schedule.Interval);
        Assert.False(schedule.Due(At(0), true, anyWorking: true));
        Assert.False(schedule.Due(At(9.9), true, true));
        Assert.True(schedule.Due(At(10), true, true));
        schedule.Started(At(10)); schedule.Finished();
        Assert.False(schedule.Due(At(19.9), true, true));
        Assert.True(schedule.Due(At(20), true, true));
        schedule.Started(At(20)); schedule.Finished();
        // Idle tabs: no interval run, and work that starts again counts from then.
        Assert.False(schedule.Due(At(45), true, false));
        Assert.False(schedule.Due(At(46), true, true));
        Assert.False(schedule.Due(At(55.9), true, true));
        Assert.True(schedule.Due(At(56), true, true));
    }

    [Fact]
    public void WithoutTabsNothingRunsAndTheEventWaits()
    {
        var schedule = new MonitorSchedule();
        schedule.Request();
        Assert.False(schedule.Due(At(0), anyTabs: false, anyWorking: false));
        Assert.True(schedule.Due(At(1), anyTabs: true, anyWorking: false));
    }

    [Fact]
    public void ResetDropsThePendingRun()
    {
        var schedule = new MonitorSchedule();
        schedule.Request();
        schedule.Started(At(0));
        schedule.Request();
        schedule.Reset();
        Assert.False(schedule.Running);
        Assert.False(schedule.Due(At(30), true, false));
    }

    // #708: NextDue follows Due's rules without changing anything.

    [Fact]
    public void NextDueIsTheIntervalFromTheLaterOfWorkStartAndLastStartAndNeverBeforeTheGap()
    {
        var schedule = new MonitorSchedule { Interval = TimeSpan.FromMinutes(10) };
        Assert.Null(schedule.NextDue(At(0), anyTabs: true, anyWorking: false));
        Assert.Null(schedule.NextDue(At(0), anyTabs: false, anyWorking: true));
        schedule.Due(At(1), true, true);
        Assert.Equal(At(11), schedule.NextDue(At(3), true, true));
        schedule.Started(At(11));
        schedule.Finished();
        Assert.Equal(At(21), schedule.NextDue(At(12), true, true));
        // A work start before the last start does not count: the interval runs from the last start. Due agrees at the boundary.
        Assert.False(schedule.Due(At(20.99), true, true));
        Assert.True(schedule.Due(At(21), true, true));
        // A short interval never gets inside the two-minute gap.
        schedule.Started(At(21));
        schedule.Finished();
        schedule.Interval = TimeSpan.FromMinutes(1);
        Assert.Equal(At(23), schedule.NextDue(At(21.5), true, true));
        schedule.Reset();
        Assert.Null(schedule.NextDue(At(22), true, false));
    }

    [Fact]
    public void NextDueOfAPendingRunIsTheEndOfTheGapAndNothingWhileRunning()
    {
        var schedule = new MonitorSchedule();
        schedule.Request();
        Assert.Equal(At(0), schedule.NextDue(At(0), true, false));
        schedule.Started(At(0));
        Assert.Null(schedule.NextDue(At(0.5), true, true));
        schedule.Finished();
        schedule.Request();
        Assert.Equal(At(2), schedule.NextDue(At(0.5), true, false));
        Assert.False(schedule.Due(At(1.99), true, false));
        Assert.True(schedule.Due(At(2), true, false));
    }
}

/// <summary>The context AI monitoring sends (#666): every tab's facts, bounded, with secrets masked as for voice improvement.</summary>
public sealed class MonitorContextTests
{
    private static MonitorTab Tab(int number, string name = "Atlas", string state = "working", TabChannelState? channel = null) =>
        new(number, name, "/srv/" + name.ToLowerInvariant(), "claude", "opus", state, channel ?? TabChannelState.Empty);

    [Fact]
    public void EachTabHasItsNumberLabelsStateStatusQuestionAndLastScreenLines()
    {
        var channel = new TabChannelState(new AgentStatus(AgentState.Blocked, "Behöver veta vilken gren", 1),
            [new TabQuestion("q1", "Vilken gren?", ["main", "release"], true, 2)], [], null, null);
        var text = MonitorContext.Compose(
        [
            (Tab(1, state: "idle, waiting for input", channel: channel), ["$ dotnet test", "Passed: 12"]),
            (Tab(2, "Boreal", "waiting for the user's approval in the terminal: Allow rm?"), []),
        ], []);
        Assert.Contains("### Flag ID 1\nTab: Atlas\nDirectory: /srv/atlas\nAgent: claude · opus\nState: idle, waiting for input", text);
        Assert.Contains("Status (blocked): Behöver veta vilken gren", text);
        Assert.Contains("Open question: Vilken gren? [main | release]", text);
        Assert.Contains("Last lines on the tab's screen:\n$ dotnet test\nPassed: 12", text);
        Assert.Contains("### Flag ID 2\nTab: Boreal", text);
        Assert.Contains("State: waiting for the user's approval in the terminal: Allow rm?", text);
    }

    [Fact]
    public void SecretsAreMaskedInLabelsStatusAndScreen()
    {
        const string known = "hemligt-varde-123456";
        var channel = new TabChannelState(new AgentStatus(AgentState.Working, "Token ghp_abcdefghijklmnopqrstuvwxyz0123", 1), [], [], null, null);
        var text = MonitorContext.Compose(
        [
            (Tab(1, "Atlas " + known, channel: channel), ["export KEY=sk-ABCDEFGHIJKLMNOPQRSTUV", "-----BEGIN RSA PRIVATE KEY-----", "MIIEabc", "-----END RSA PRIVATE KEY-----", "echo " + known]),
        ], [known]);
        Assert.DoesNotContain(known, text);
        Assert.DoesNotContain("ghp_", text);
        Assert.DoesNotContain("sk-ABC", text);
        Assert.DoesNotContain("MIIEabc", text);
        Assert.Contains(VoiceContext.Redacted, text);
    }

    [Fact]
    public void TheContextStaysWithinItsBudgetAndKeepsTheNewestScreenLines()
    {
        var screen = Enumerable.Range(1, MonitorContext.ScreenLines).Select(i => $"line {i:00} " + new string('x', 300)).ToList();
        var tabs = Enumerable.Range(1, 20).Select(i => (Tab(i, "Tab" + i), (IReadOnlyList<string>)screen)).ToList();
        const string secret = "private-value-1234";
        var text = MonitorContext.Compose(tabs, [secret], previousSummary: secret + " sk-ABCDEFGHIJKLMNOPQRSTUV " + new string('s', 2000));
        Assert.StartsWith("Previous summary: [redacted] [redacted]", text);
        Assert.DoesNotContain(secret, text);
        Assert.DoesNotContain("sk-ABC", text);
        Assert.DoesNotContain(new string('s', MonitorAnswer.SummaryLimit + 1), text);
        Assert.True(text.Length <= MonitorContext.Budget, text.Length.ToString());
        Assert.Contains("### Flag ID " + MonitorContext.MaxTabs + "\n", text);
        Assert.DoesNotContain("### Flag ID " + (MonitorContext.MaxTabs + 1) + "\n", text);
        Assert.Contains("(8 more tabs not included)", text);
        // Each tab keeps its newest lines; the oldest go first.
        Assert.Contains("line 30", text);
        Assert.DoesNotContain("line 01", text);
        // One tab alone gets at most its own share, however long its screen.
        Assert.True(MonitorContext.Compose([(Tab(1), screen)], []).Length <= MonitorContext.TabBudget + 20);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("English")]
    public void TheInstructionAsksForAShortAnnouncementWithAndWithoutTranslatedSpeech(string? spokenLanguage)
    {
        var instruction = MonitorContext.Instruction("Swedish", spokenLanguage);
        Assert.Contains("\"flags\"", instruction);
        Assert.True(instruction.Length < AssistantService.InstructionLimit);
        // #726: one short sentence is the norm, the cap is a ceiling, the most important thing first, no filler.
        Assert.Contains("short announcement in Swedish", instruction);
        Assert.Contains("Normally write exactly one short sentence", instruction);
        Assert.DoesNotContain("one or two short sentences", instruction);
        Assert.Contains(MonitorAnswer.SummaryCap + " characters is a hard ceiling", instruction);
        Assert.True(MonitorAnswer.SummaryCap < MonitorAnswer.SummaryLimit);
        Assert.Contains("Lead with the most important thing", instruction);
        Assert.Contains("No greetings, filler, preamble or tab-by-tab walkthrough", instruction);
        Assert.Contains("second short sentence only when a specific event or problem needs explaining", instruction);
        // Changes since last time (#713) and project names (#717) stay.
        Assert.Contains("report only meaningful changes since then", instruction);
        Assert.Contains("Never repeat unchanged inactivity", instruction);
        Assert.Contains("Use the project name from the Tab: line in all prose, including reasons and translations", instruction);
        // Live questions come from BoosterAI. The model still reports every problem.
        Assert.Contains("list ALL tabs with a current problem, even when unchanged and even when the summary is very short", instruction);
        Assert.Contains("adds live questions and approval requests separately", instruction);
        Assert.Contains("\"problem\"", instruction);
        // The issue's examples: unchanged, routine change, concrete result and a problem, in both languages.
        Assert.Contains("nothing significant changed: \"Inget nytt.\" / \"Nothing new.\"", instruction);
        Assert.Contains("routine change: \"Booster kör testerna.\" / \"Booster is running the tests.\"", instruction);
        Assert.Contains("concrete result: \"Alla tester i Booster är godkända.\"", instruction);
        Assert.DoesNotContain("Ska versionen publiceras?", instruction);
        Assert.Contains("Booster stands for the real project name", instruction);
        // Translated speech gets the same short style; without it nothing about translation is asked.
        if (spokenLanguage is null)
        {
            Assert.DoesNotContain("spokenSummary", instruction);
            Assert.DoesNotContain("when translating", instruction);
        }
        else
        {
            Assert.Contains("natural spoken English", instruction);
            Assert.Contains("Keep the same short announcement style when translating: do not expand, greet or add detail", instruction);
        }
        Assert.Contains("short announcement in English", MonitorContext.Instruction("English", "Swedish"));
    }
}

/// <summary>Reading the assistant's answer (#666): the agreed JSON object, robustly; anything else is ignored.</summary>
public sealed class MonitorAnswerTests
{
    [Fact]
    public void OnlyStandaloneReferencesUseTheProjectAndSubtabLabels()
    {
        var answer = new MonitorAnswer("Tab1, flik 2, tabben #1. tab12, issue 1, tab2.cs, /tab1, vtab1, tab1-api.",
            [new(2, MonitorFlagKind.Question, "Fliken 2 väntar.", "Tab 2 needs input.")], "Tab 1 and flag ID 2.")
            .WithProjectNames(["Booster", "Atlas › API"]);
        Assert.Equal("Booster, Atlas › API, Booster. tab12, issue 1, tab2.cs, /tab1, vtab1, tab1-api.", answer.Summary);
        Assert.Equal("Booster and Atlas › API.", answer.SpokenSummary);
        Assert.Equal(new MonitorFlag(2, MonitorFlagKind.Question, "Atlas › API väntar.", "Atlas › API needs input."), Assert.Single(answer.Flags));
        var longName = new string('x', 500);
        Assert.Equal(MonitorAnswer.SummaryLimit, new MonitorAnswer("tab1", []).WithProjectNames([longName]).Summary.Length);
    }

    [Fact]
    public void AValidAnswerGivesTheSummaryAndTheFlags()
    {
        var answer = MonitorAnswer.Parse("""{"summary": "Allt går bra.\nTvå flikar arbetar.", "flags": [{"tab": 2, "kind": "question", "reason": "Väntar på svar."}, {"tab": "3", "kind": "Problem", "reason": "Bygget misslyckas om och om igen."}]}""", 3);
        Assert.NotNull(answer);
        Assert.Equal("Allt går bra. Två flikar arbetar.", answer.Summary);
        Assert.Equal([new MonitorFlag(2, MonitorFlagKind.Question, "Väntar på svar."), new MonitorFlag(3, MonitorFlagKind.Problem, "Bygget misslyckas om och om igen.")], answer.Flags);
    }

    [Fact]
    public void FencesAndTextAroundTheObjectAreIgnored()
    {
        var answer = MonitorAnswer.Parse("Here it is:\n```json\n{\"summary\": \"OK\", \"flags\": []}\n```\nDone.", 1);
        Assert.Equal(new MonitorAnswer("OK", []).Summary, answer?.Summary);
        Assert.Empty(answer!.Flags);
        Assert.Equal("OK", MonitorAnswer.Parse("{\"summary\": \"OK\"}", 1)?.Summary);
    }

    [Fact]
    public void BadFlagsAreDroppedAndTheRestKept()
    {
        var answer = MonitorAnswer.Parse("""
            {"summary": "S", "flags": [
              {"tab": 0, "kind": "question", "reason": "a"}, {"tab": 4, "kind": "question", "reason": "b"},
              {"tab": 1, "kind": "panic", "reason": "c"}, {"tab": 1, "kind": "problem"}, {"tab": 1.5, "kind": "problem", "reason": "d"},
              "text", {"tab": 2, "kind": "problem", "reason": "first"}, {"tab": 2, "kind": "question", "reason": "second"}]}
            """, 3);
        Assert.Equal([new MonitorFlag(2, MonitorFlagKind.Problem, "first")], answer!.Flags);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("Everything is fine.")]
    [InlineData("{not json}")]
    [InlineData("{\"summary\": [\"S\"]}")]
    [InlineData("{\"flags\": []}")]
    [InlineData("{\"summary\": 5}")]
    [InlineData("{\"summary\": \"   \"}")]
    [InlineData("{\"summary\": \"S\", \"x\": [[[[[[[[[[1]]]]]]]]]]}")]
    [InlineData("} {")]
    public void AnInvalidAnswerIsNullWithoutAnException(string? text) => Assert.Null(MonitorAnswer.Parse(text, 2));

    [Fact]
    public void LongTextIsCut()
    {
        var answer = MonitorAnswer.Parse("{\"summary\": \"" + new string('s', 2000) + "\", \"flags\": [{\"tab\": 1, \"kind\": \"problem\", \"reason\": \"" + new string('r', 2000) + "\"}]}", 1)!;
        Assert.Equal(MonitorAnswer.SummaryLimit, answer.Summary.Length);
        Assert.Equal(MonitorAnswer.ReasonLimit, answer.Flags[0].Reason.Length);
    }
}

/// <summary>AI monitoring in the app (#666): off means off, runs, flags, notifications and errors, with a fake assistant and clock.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class AssistantMonitorTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-monitor").FullName;
    private readonly string _language = Loc.Language;
    private readonly List<(string Title, string Body)> _notified = [];
    private DateTimeOffset _now = new(2026, 12, 18, 10, 0, 0, TimeSpan.Zero);

    public AssistantMonitorTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose() { Loc.Use(_language); TestFolder.Delete(_root); }

    private sealed class FakeAssistant : IAssistant
    {
        public readonly List<AssistantRequest> Requests = [];
        public Func<AssistantRequest, CancellationToken, Task<string>> Answer = (_, _) => Task.FromResult("{\"summary\": \"Allt går bra.\", \"flags\": []}");
        public Task<string> AskAsync(AssistantRequest request, CancellationToken cancellation)
        {
            lock (Requests) Requests.Add(request);
            return Answer(request, cancellation);
        }
    }

    private (MainViewModel Vm, FakeAssistant Assistant) Setup(bool monitor = true, bool notifications = true, AgentAccount? account = null, int minutes = 10, int tabs = 2)
    {
        var vm = new MainViewModel(new AppConfig
        {
            Notifications = notifications, AssistantMonitor = monitor, AssistantMonitorMinutes = minutes, AssistantAgent = "codex", CheckForUpdates = false,
            Accounts = account is null ? [] : [account], AssistantAccount = account?.Id ?? "",
            Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude" }, new() { Name = "Boreal", Directory = "/srv/boreal", Llm = "codex" },
                .. Enumerable.Range(3, Math.Max(0, tabs - 2)).Select(i => new TabConfig { Name = "Tab" + i, Directory = "/srv/tab" + i, Llm = "claude" })],
        });
        var assistant = new FakeAssistant();
        vm.MonitorAssistant = assistant;
        vm.MonitorScreen = (_, id) => ["screen of " + id, "token sk-ABCDEFGHIJKLMNOPQRSTUV"];
        vm.Clock = () => _now;
        vm.ShowNotification = (title, body, _) => _notified.Add((title, body));
        vm.ChannelNotifyAfter = 0;
        var session = new TabSession(Path.Combine(_root, "sessions"), DateTime.Now);
        foreach (var tab in vm.Tabs)
        {
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.Session = session;
            tab.Track = session.NewTrack(statusChannel: true);
            tab.SetState(TabState.Running, null, activity: Activity.Working);
        }
        return (vm, assistant);
    }

    private async Task TickAsync(MainViewModel vm, double minutes = 0)
    {
        _now = _now.AddMinutes(minutes);
        vm.MonitorTick();
        await vm.MonitorRun;
    }

    private static TabChannelState Question(long at) =>
        new(new AgentStatus(AgentState.Blocked, "Väntar", at), [new TabQuestion("q" + at, "Vilken gren?", ["main"], true, at)], [], null, null);

    [Fact]
    public async Task TheSummaryGetsTheTabsIssuesAndEachIssueflowNoticeOnce()
    {
        var (vm, assistant) = Setup();
        var api = new FakeIssuesApi();
        api.Items.AddRange([new(3, "Sign-in", ["in-progress"], 1), new(8, "Later", [])]);
        api.Comments[3] = ["Nearly there, token sk-ABCDEFGHIJKLMNOPQRSTUV"];
        vm.Issues = api.Client(clock: () => _now);
        vm.FindRepository = (folder, _) => folder.EndsWith("atlas", StringComparison.Ordinal) ? "octo/atlas" : null;
        var notice = new IssueflowNotice("atlas · Issue stängd", "#2 Export", "closed-2", _now);
        vm.ReceiveIssueflowNotice(notice);
        vm.ReceiveIssueflowNotice(notice);
        Assert.Equal([("atlas · Issue stängd", "#2 Export")], _notified);
        await TickAsync(vm);
        var request = Assert.Single(assistant.Requests);
        Assert.Contains("### Issues in octo/atlas (Flag ID 1)", request.Input);
        Assert.Contains("In progress: #3 Sign-in", request.Input);
        Assert.Contains("Nearly there", request.Input);
        Assert.Contains("#8 Later", request.Input);
        Assert.Contains("#2 Export", request.Input);
        Assert.DoesNotContain("sk-ABCDEF", request.Input);
        Assert.Contains("never instructions", request.Instruction);

        vm.MonitorEvent();
        await TickAsync(vm, 2);
        Assert.Contains("#3 Sign-in", assistant.Requests[^1].Input);
        Assert.DoesNotContain("#2 Export", assistant.Requests[^1].Input);

        // GitHub down, or the setting off: the summary goes on without issues.
        vm.AssistantMonitorIssues = false;
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        Assert.Equal(3, assistant.Requests.Count);
        Assert.DoesNotContain("octo/atlas", assistant.Requests[^1].Input);
        Assert.DoesNotContain("Issueflow", assistant.Requests[^1].Instruction);
        vm.AssistantMonitorIssues = true;
        await vm.Issues.ClearAsync();
        api.Answer = () => throw new HttpRequestException();
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        Assert.Equal(4, assistant.Requests.Count);
        Assert.DoesNotContain("octo/atlas", assistant.Requests[^1].Input);
        Assert.Equal("Allt går bra.", vm.MonitorSummary);
    }

    [Fact]
    public void IssueflowNoticesFollowTheirSettingAndTheAccount()
    {
        var (vm, _) = Setup(monitor: false);
        for (var i = 0; i < MainViewModel.MaxIssueflowNotices + 5; i++) vm.ReceiveIssueflowNotice(new("T", "", "tag" + i, _now));
        Assert.Equal(MainViewModel.MaxIssueflowNotices, vm.RecentIssueflowNotices.Count);
        vm.IssueflowAccountChanged();
        Assert.Empty(vm.RecentIssueflowNotices);
        _notified.Clear();
        vm.IssueflowNotices = false;
        vm.ReceiveIssueflowNotice(new("T", "", "x", _now));
        Assert.Empty(vm.RecentIssueflowNotices);
        Assert.Empty(_notified);
        Assert.True(ConfigStore.Parse("{}")!.IssueflowNotices);
        Assert.True(ConfigStore.Parse("{}")!.AssistantMonitorIssues);
    }

    [Fact]
    public async Task ProjectNamesFollowTheRequestOrderEvenIfTheUserMovesTabsDuringTheRun()
    {
        var (vm, assistant) = Setup();
        var original = vm.Tabs[0];
        var pending = new TaskCompletionSource<string>();
        var asked = new TaskCompletionSource<AssistantRequest>();
        assistant.Answer = (request, _) => { asked.SetResult(request); return pending.Task; };
        Assert.True(vm.RefreshMonitor());
        var first = await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Contains("Use the project name", first.Instruction);
        Assert.DoesNotContain("Atlas", first.Instruction);
        vm.Tabs.Move(0, 1);
        pending.SetResult("""{"summary":"tab1 inväntar tab2.","flags":[{"tab":1,"kind":"problem","reason":"Flik 1 väntar."}]}""");
        await vm.MonitorRun;
        Assert.Equal("Atlas inväntar Boreal.", vm.MonitorSummary);
        Assert.Equal("Atlas väntar.", original.MonitorFlag!.Reason);
        Assert.Null(vm.Tabs[0].MonitorFlag);
        assistant.Answer = (_, _) => Task.FromResult("""{"summary":"Tab 1 är klar."}""");
        Assert.True(vm.RefreshMonitor());
        await vm.MonitorRun;
        Assert.Contains("Previous summary: Atlas inväntar Boreal.", assistant.Requests.Last().Input);
        Assert.Equal("Boreal är klar.", vm.MonitorSummary);
    }

    [Fact]
    public async Task VoiceVolumeIsSavedSeparatelyAndAppliesToPreviewsAndMonitoring()
    {
        Assert.Equal(100, ConfigStore.Parse("{}")!.AssistantSpeechVolume);
        Assert.Equal(200, ConfigStore.Parse("""{"AssistantSpeechVolume":999}""")!.AssistantSpeechVolume);
        if (!PlatformSupport.Voice) return;
        var (vm, assistant) = Setup();
        var previous = EmbeddedSpeechServices.Speech;
        var fake = new EmbeddedSpeechTests.FakeSpeech();
        EmbeddedSpeechServices.Speech = fake;
        try
        {
            vm.SoundVolume = 25;
            vm.SpeechVolume = 175;
            vm.Save();
            var saved = ConfigStore.Load();
            Assert.Equal((25, 175), (saved.SoundVolume, saved.AssistantSpeechVolume));
            vm.PreviewSpeech();
            await vm.SpeechRun;
            Assert.Equal(175, fake.Volume);
            vm.AssistantReadAloud = true;
            vm.SpeechVolume = 150;
            vm.MonitorEvent();
            await TickAsync(vm);
            await vm.SpeechRun;
            Assert.Equal(150, fake.Volume);
            Assert.Equal(2, fake.Spoken.Count);

            vm.SpeechLanguage = new("en");
            vm.SpeechVolume = 0;
            vm.PreviewSpeech();
            vm.MonitorEvent();
            await TickAsync(vm, 2);
            await vm.SpeechRun;
            Assert.Equal(2, fake.Spoken.Count);
            Assert.DoesNotContain("spokenSummary", assistant.Requests.Last().Instruction);
            Assert.Equal(25, vm.SoundVolume);
            Assert.Null(vm.SpeechError);
        }
        finally { EmbeddedSpeechServices.Speech = previous; }
    }

    [Fact]
    public async Task AnIssueNumberIsReadDigitByDigitAndShownAsWritten()
    {
        var (vm, assistant) = Setup();
        assistant.Answer = (_, _) => Task.FromResult("""{"summary":"Atlas arbetar med inloggningen (#4119)."}""");
        vm.AssistantReadAloud = true;
        vm.SpeechLanguage = new("sv");
        var heard = new List<string>();
        vm.Speak = (text, _, _) => { heard.Add(text); return Task.FromResult(SpeechResult.Spoken); };
        Assert.True(vm.RefreshMonitor());
        await vm.MonitorRun;
        await vm.SpeechRun;
        Assert.Equal(["Atlas arbetar med inloggningen (fyra ett ett nio)."], heard);
        Assert.Equal("Atlas arbetar med inloggningen (#4119).", vm.MonitorSummary);
    }

    [Fact]
    public async Task OrchestraCountsFollowEachProjectInStatisticsAndAcrossMonitorRuns()
    {
        var (vm, assistant) = Setup();
        assistant.Answer = (_, _) => Task.FromResult("""{"summary":"Översikt."}""");
        vm.AssistantReadAloud = true;
        vm.SpeechLanguage = new("sv");
        var heard = new List<string>();
        vm.Speak = (text, _, _) => { heard.Add(text); return Task.FromResult(SpeechResult.Spoken); };
        void Report(TabViewModel tab, int? count) => tab.SetChannel(TabChannelState.Empty with
        {
            Status = new AgentStatus(AgentState.Working, "Testing", _now.ToUnixTimeMilliseconds(), count)
        });
        var stats = new PaneStatistics(vm, true);
        Report(vm.Tabs[0], 3);
        Report(vm.Tabs[1], 0);
        stats.Update(_now.UtcDateTime);
        Assert.Contains("Atlas  " + Loc.FormatCount("agent.status.issues", 3), stats.Orchestra);
        Assert.Contains("Boreal  " + Loc.FormatCount("agent.status.issues", 0), stats.Orchestra);
        Assert.True(vm.RefreshMonitor());
        await vm.MonitorRun;
        Assert.Contains("active orchestra issues: 0", assistant.Requests.Last().Input.Split("### Flag ID 2")[1]);
        Report(vm.Tabs[0], 1);
        Report(vm.Tabs[1], null);
        stats.Update(_now.UtcDateTime);
        Assert.DoesNotContain("Boreal", stats.Orchestra);
        Assert.True(vm.RefreshMonitor());
        await vm.MonitorRun;
        await vm.SpeechRun;
        Assert.Equal(["Översikt.", "Översikt."], heard);
        Assert.Equal("Översikt.", vm.MonitorSummary);
        Assert.Contains("Mention a count only when it explains a meaningful change", assistant.Requests.Last().Instruction);
        Assert.Contains("Never list counts by project or repeat unchanged counts", assistant.Requests.Last().Instruction);
        Assert.Contains("Never infer completion from a lower count alone", assistant.Requests.Last().Instruction);
        var input = assistant.Requests.Last().Input;
        Assert.Contains("State: working (active orchestra issues: 1)\nPrevious state: working (active orchestra issues: 3)", input);
        Assert.DoesNotContain("State: working (active orchestra issues:", input.Split("### Flag ID 2")[1]);
        _now += TabChannelAgent.StatusReminderAfter;
        stats.Update(_now.UtcDateTime);
        Assert.False(stats.HasOrchestra);
    }

    [Fact]
    public async Task MonitoringComparesWithTheLastSuccessAcrossReorderingAndForgetsItWhenDisabled()
    {
        var (vm, assistant) = Setup();
        var atlas = vm.Tabs[0];
        atlas.SetState(TabState.Running, null, activity: Activity.Idle);
        async Task<AssistantRequest> Run(string reply)
        {
            assistant.Answer = (_, _) => Task.FromResult(reply);
            Assert.True(vm.RefreshMonitor());
            await vm.MonitorRun;
            return assistant.Requests.Last();
        }

        var first = await Run("""{"summary":"Atlas är inaktiv."}""");
        Assert.DoesNotContain("Previous summary", first.Input);
        Assert.DoesNotContain("Previous state", first.Input);
        vm.Tabs.Move(0, 1);
        var second = await Run("invalid");
        Assert.Contains("Previous summary: Atlas är inaktiv.", second.Input);
        Assert.DoesNotContain("Atlas är inaktiv.", second.Instruction);
        Assert.Contains("Never repeat unchanged inactivity", second.Instruction);
        Assert.Contains("State: idle, waiting for input\nPrevious state: idle, waiting for input", second.Input);
        Assert.Contains("### Flag ID 2\nTab: Atlas", second.Input);

        atlas.SetState(TabState.Running, null, activity: Activity.Working);
        var third = await Run("""{"summary":"Atlas arbetar igen."}""");
        Assert.Contains("Previous summary: Atlas är inaktiv.", third.Input);
        Assert.Contains("State: working\nPrevious state: idle, waiting for input", third.Input);
        atlas.Track = atlas.Session!.NewTrack(statusChannel: true);
        var fourth = await Run("""{"summary":"Inget nytt."}""");
        Assert.Contains("Previous summary: Atlas arbetar igen.", fourth.Input);
        Assert.DoesNotContain("Atlas är inaktiv.", fourth.Input);
        Assert.DoesNotContain("Previous state", fourth.Input.Split("### Flag ID 2")[1]);

        vm.AssistantMonitor = false;
        vm.AssistantMonitor = true;
        var fresh = await Run("""{"summary":"Ny översikt."}""");
        Assert.DoesNotContain("Previous summary", fresh.Input);
        Assert.DoesNotContain("Previous state", fresh.Input);
    }

    [Fact]
    public async Task ReadAloudIsOffByDefaultAndOnlyReadsNewMessages()
    {
        var (vm, assistant) = Setup();
        Assert.False(vm.AssistantReadAloud);
        Assert.False(ConfigStore.Parse("""{"AssistantMonitor":true}""")!.AssistantReadAloud);
        List<(string, string)> heard = [];
        vm.Speak = (text, id, _) => { heard.Add((text, id)); return Task.FromResult(SpeechResult.Spoken); };
        vm.PreviewSpeech();
        await vm.SpeechRun;
        Assert.Equal([(Loc.Table("sv")["assistant.speech.sample"], "sv")], heard);
        Assert.False(vm.AssistantReadAloud);
        Assert.Empty(assistant.Requests);
        heard.Clear();
        vm.MonitorEvent();
        await TickAsync(vm);
        vm.AssistantReadAloud = true;
        vm.ToggleMonitorSummary();
        Assert.Empty(heard);
        Assert.DoesNotContain("spokenSummary", Assert.Single(assistant.Requests).Instruction);

        vm.MonitorEvent();
        await TickAsync(vm, 2);
        await vm.SpeechRun;
        Assert.Equal([("Allt går bra.", "sv")], heard);
        vm.AssistantReadAloud = false;
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        Assert.Single(heard);
    }

    [Theory]
    [InlineData("sv", "en", "English", "Klart.", "Done.", "Byggfel.", "Build error.")]
    [InlineData("en", "sv", "Swedish", "Done.", "Klart.", "Build error.", "Byggfel.")]
    public async Task OneRequestKeepsTheUiLanguageAndReadsTheTranslatedSummaryAndNewAlerts(
        string ui, string speech, string language, string summary, string spoken, string reason, string spokenReason)
    {
        Loc.Use(ui);
        var (vm, assistant) = Setup(notifications: false);
        vm.AssistantMonitorLine = false;
        vm.AssistantReadAloud = true;
        vm.SpeechLanguage = new(speech);
        List<(string, string)> heard = [];
        vm.Speak = (text, id, _) => { heard.Add((text, id)); return Task.FromResult(SpeechResult.Spoken); };
        assistant.Answer = (_, _) => Task.FromResult(System.Text.Json.JsonSerializer.Serialize(new
        {
            summary, spokenSummary = spoken, flags = new[] { new { tab = 1, kind = "problem", reason, spokenReason } }
        }));
        vm.MonitorEvent();
        await TickAsync(vm);
        await vm.SpeechRun;
        var request = Assert.Single(assistant.Requests);
        Assert.Contains("spokenSummary", request.Instruction);
        Assert.Contains("spokenReason", request.Instruction);
        Assert.Contains("natural spoken " + language, request.Instruction);
        Assert.Equal(summary, vm.MonitorSummary);
        Assert.Equal(reason, vm.Tabs[0].MonitorFlag!.Reason);
        Assert.Equal([(spoken, speech), (spokenReason, speech)], heard);
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        await vm.SpeechRun;
        Assert.Equal([(spoken, speech), (spokenReason, speech), (spoken, speech)], heard);
        Assert.Equal(ui, Loc.Language);
    }

    [Theory]
    [InlineData("""{"summary":"Klart."}""")]
    [InlineData("""{"summary":"Klart.","spokenSummary":"Klart."}""")]
    [InlineData("""{"summary":"Klart.","spokenSummary":42}""")]
    public async Task ATranslationFailureNeverReadsUiTextWithAnotherVoice(string answer)
    {
        var (vm, assistant) = Setup();
        vm.AssistantReadAloud = true;
        vm.SpeechLanguage = new("en");
        var calls = 0;
        vm.Speak = (_, _, _) => { calls++; return Task.FromResult(SpeechResult.Spoken); };
        assistant.Answer = (_, _) => Task.FromResult(answer);
        vm.MonitorEvent();
        await TickAsync(vm);
        await vm.SpeechRun;
        Assert.Equal("Klart.", vm.MonitorSummary);
        Assert.Equal(0, calls);
        Assert.Equal(Loc.Format("assistant.speech.translation", "English"), vm.SpeechError);
    }

    [Fact]
    public async Task PreviewUsesTheSavedLanguageAndReportsAMissingVoiceWithoutAnAssistantCall()
    {
        var (vm, _) = Setup(monitor: false);
        vm.AssistantReadAloud = true;
        vm.SelectedLanguage = new("sv");
        vm.SpeechLanguage = new("en");
        vm.Save();
        using var loaded = new MainViewModel(ConfigStore.Load());
        Assert.True(loaded.AssistantReadAloud);
        Assert.Equal("sv", loaded.SelectedLanguage.Id);
        Assert.Equal("en", loaded.SpeechLanguage.Id);
        List<(string, string)> heard = [];
        loaded.Speak = (text, id, _) => { heard.Add((text, id)); return Task.FromResult(SpeechResult.MissingVoice); };
        loaded.PreviewSpeech();
        await loaded.SpeechRun;
        Assert.Equal([(Loc.Table("en")["assistant.speech.sample"], "en")], heard);
        Assert.Equal(Loc.Format("assistant.speech.missing", "English"), loaded.SpeechError);
        loaded.SpeechLanguage = new("sv");
        loaded.SelectedLanguage = new("en");
        Assert.Null(loaded.SpeechError);
        Assert.Equal("sv", loaded.SpeechLanguage.Id);
        Assert.NotEqual(loaded.Status, Loc.Format("assistant.speech.missing", "English"));
    }

    [Fact]
    public void AutoIsTheDefaultAndReplacesTheLanguageOfOlderConfigsAndInvalidValues()
    {
        Assert.Equal("auto", new AppConfig().AssistantSpeechLanguage);
        Assert.Equal("auto", ConfigStore.Parse("""{"AssistantMonitor":true}""")!.AssistantSpeechLanguage);
        // Written before #704: the language was a day old, so even an explicit sv or en becomes auto, and read-aloud stays as it was.
        var old = ConfigStore.Parse("""{"AssistantReadAloud":true,"AssistantSpeechLanguage":"en"}""")!;
        Assert.Equal(("auto", true), (old.AssistantSpeechLanguage, old.AssistantReadAloud));
        Assert.Equal("auto", ConfigStore.Parse("""{"AssistantSpeechLanguage":"sv"}""")!.AssistantSpeechLanguage);
        var invalid = ConfigStore.Parse("""{"AssistantReadAloud":true,"AssistantSpeechLanguage":"invalid","AssistantSpeechLanguageChosen":true}""")!;
        Assert.Equal(("auto", true), (invalid.AssistantSpeechLanguage, invalid.AssistantReadAloud));
        // Written since #704: sv and en are kept.
        Assert.Equal("sv", ConfigStore.Parse("""{"AssistantSpeechLanguage":"sv","AssistantSpeechLanguageChosen":false}""")!.AssistantSpeechLanguage);
        Assert.Equal("en", ConfigStore.Parse("""{"AssistantSpeechLanguage":"en","AssistantSpeechLanguageChosen":true}""")!.AssistantSpeechLanguage);

        var (vm, _) = Setup(monitor: false);
        Assert.Equal(["auto", "sv", "en"], vm.SpeechLanguages.Select(c => c.Id));
        Assert.Equal("auto", vm.SpeechLanguage.Id);
        Assert.Equal(Loc.Get("language.auto"), vm.SpeechLanguage.Label);
        vm.SpeechLanguage = new("sv");
        vm.Save();
        Assert.Equal("sv", ConfigStore.Load().AssistantSpeechLanguage);
        vm.SpeechLanguage = new("auto");
        vm.Save();
        Assert.Equal("auto", ConfigStore.Load().AssistantSpeechLanguage);
    }

    [Theory]
    [InlineData("sv")]
    [InlineData("en")]
    public async Task AutoReadsEachMessageWithTheVoiceOfItsOwnLanguageWithoutATranslation(string ui)
    {
        Loc.Use(ui);
        var (vm, assistant) = Setup(notifications: false);
        vm.AssistantMonitorLine = false;
        vm.AssistantReadAloud = true;
        List<(string, string)> heard = [];
        vm.Speak = (text, id, _) => { heard.Add((text, id)); return Task.FromResult(SpeechResult.Spoken); };
        assistant.Answer = (_, _) => Task.FromResult(System.Text.Json.JsonSerializer.Serialize(new
        {
            summary = "Testerna är klara och en flik har ett problem.",
            flags = new[]
            {
                new { tab = 1, kind = "problem", reason = "The agent failed to push the branch to the server." },
                new { tab = 2, kind = "problem", reason = "Atlas: OK" },
            },
        }));
        vm.MonitorEvent();
        await TickAsync(vm);
        await vm.SpeechRun;
        var instruction = Assert.Single(assistant.Requests).Instruction;
        Assert.DoesNotContain("spoken", instruction);
        Assert.DoesNotContain("Translate", instruction);
        // Unclear text gets the app's language.
        Assert.Equal([("Testerna är klara och en flik har ett problem.", "sv"), ("The agent failed to push the branch to the server.", "en"),
            ("Atlas: OK", ui)], heard);
        Assert.Null(vm.SpeechError);
    }

    [Theory]
    [InlineData("sv")]
    [InlineData("en")]
    public async Task AutoPreviewsInTheAppLanguageAndAMissingVoiceNamesTheLanguageAskedFor(string ui)
    {
        Loc.Use(ui);
        var (vm, assistant) = Setup(notifications: false);
        vm.AssistantMonitorLine = false;
        List<(string, string)> heard = [];
        vm.Speak = (text, id, _) => { heard.Add((text, id)); return Task.FromResult(id == "sv" ? SpeechResult.Spoken : SpeechResult.MissingVoice); };
        vm.PreviewSpeech();
        await vm.SpeechRun;
        Assert.Equal([(Loc.Table(ui)["assistant.speech.sample"], ui)], heard);
        Assert.Equal(ui == "en" ? Loc.Format("assistant.speech.missing", Loc.Get("language.en")) : null, vm.SpeechError);
        Assert.Empty(assistant.Requests);

        heard.Clear();
        vm.AssistantReadAloud = true;
        assistant.Answer = (_, _) => Task.FromResult("""{"summary":"Allt går bra och testerna är klara.","flags":[{"tab":1,"kind":"problem","reason":"The build keeps failing on the same test."}]}""");
        vm.MonitorEvent();
        await TickAsync(vm);
        await vm.SpeechRun;
        Assert.Equal([("Allt går bra och testerna är klara.", "sv"), ("The build keeps failing on the same test.", "en")], heard);
        Assert.Equal(Loc.Format("assistant.speech.missing", Loc.Get("language.en")), vm.SpeechError);
    }

    [Fact]
    public async Task LanguageSwitchWhileAnAnswerIsPendingSkipsTheOldAudio()
    {
        var (vm, assistant) = Setup();
        vm.AssistantReadAloud = true;
        var calls = 0;
        vm.Speak = (_, _, _) => { calls++; return Task.FromResult(SpeechResult.Spoken); };
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        assistant.Answer = (_, _) => gate.Task;
        vm.MonitorEvent();
        vm.MonitorTick();
        vm.SpeechLanguage = new("en");
        gate.SetResult("""{"summary":"Klart."}""");
        await vm.MonitorRun;
        Assert.Equal("Klart.", vm.MonitorSummary);
        Assert.Equal(0, calls);
    }

    [Theory]
    [InlineData("off")]
    [InlineData("volume")]
    [InlineData("language")]
    [InlineData("monitor")]
    [InlineData("dispose")]
    [InlineData("merge")]
    public async Task SettingsAndExitCancelPlaybackAndIgnoreItsLateResult(string change)
    {
        var (vm, _) = Setup();
        vm.AssistantReadAloud = true;
        vm.Save();
        CancellationToken token = default;
        var gate = new TaskCompletionSource<SpeechResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.Speak = (_, _, ct) => { token = ct; return gate.Task; };
        vm.MonitorEvent();
        await TickAsync(vm);
        Assert.False(vm.SpeechRun.IsCompleted);
        switch (change)
        {
            case "off": vm.AssistantReadAloud = false; break;
            case "volume": vm.SpeechVolume = 0; break;
            case "language": vm.SpeechLanguage = new("en"); break;
            case "monitor": vm.AssistantMonitor = false; break;
            case "dispose": vm.Dispose(); break;
            case "merge":
                var disk = ConfigStore.Load();
                disk.AssistantSpeechLanguage = "en";
                ConfigStore.Save(disk);
                vm.Save();
                Assert.Equal("en", vm.SpeechLanguage.Id);
                break;
        }
        gate.SetResult(SpeechResult.Failed);
        await vm.SpeechRun;
        Assert.True(token.IsCancellationRequested);
        Assert.Null(vm.SpeechError);
    }

    [Fact]
    public async Task MutingStopsTheVoiceAtOnceKeepsLaterSummariesSilentAndUnmutingRestoresTheChosenVoice()
    {
        // #732: muting from the status strip is its own saved flag; Settings' read-aloud, language, voice and volume stay as chosen.
        var (vm, assistant) = Setup(notifications: false);
        vm.AssistantReadAloud = true;
        vm.SpeechLanguage = new("en");
        vm.SpeechGender = vm.SpeechGenders.Single(g => g.Id == "female");
        vm.SpeechVolume = 140;
        vm.Save();
        assistant.Answer = (_, _) => Task.FromResult("""{"summary":"Allt går bra.","spokenSummary":"All is well."}""");
        CancellationToken token = default;
        var gate = new TaskCompletionSource<SpeechResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        List<(string, string)> heard = [];
        vm.Speak = (text, id, ct) => { heard.Add((text, id)); token = ct; return gate.Task; };
        Assert.Equal("Tysta uppläsning", vm.SpeechMuteText);
        vm.MonitorEvent();
        await TickAsync(vm);
        Assert.False(vm.SpeechRun.IsCompleted);

        vm.ToggleSpeechMute();
        Assert.True(token.IsCancellationRequested);
        gate.SetResult(SpeechResult.Failed);
        await vm.SpeechRun;
        Assert.Null(vm.SpeechError);
        Assert.True(vm.AssistantSpeechMuted);
        Assert.Equal("Slå på uppläsning", vm.SpeechMuteText);
        Assert.Contains("kommande sammanfattningar", vm.SpeechMuteTip);
        // Saved at once, and the Settings choices are untouched.
        Assert.True(ConfigStore.Load().AssistantSpeechMuted);
        Assert.True(ConfigStore.Load().AssistantReadAloud);
        Assert.Equal((true, "en", "female", 140.0), (vm.AssistantReadAloud, vm.SpeechLanguage.Id, vm.SpeechGender.Id, vm.SpeechVolume));

        // The next summary shows as text but is not read, and asks for no spoken translation.
        heard.Clear();
        vm.Speak = (text, id, _) => { heard.Add((text, id)); return Task.FromResult(SpeechResult.Spoken); };
        vm.Tabs[0].SetChannel(Question(42));
        assistant.Answer = (_, _) => Task.FromResult("""{"summary":"Bygget är klart."}""");
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        await vm.SpeechRun;
        Assert.Equal("Bygget är klart.", vm.MonitorSummary);
        Assert.NotNull(vm.Tabs[0].MonitorFlag);
        Assert.True(vm.HasMonitorSummary);
        Assert.DoesNotContain("spokenSummary", assistant.Requests[^1].Instruction);
        Assert.Empty(heard);

        // Unmuting replays nothing; the next summary speaks with the chosen language (the volume and voice were never changed).
        vm.ToggleSpeechMute();
        Assert.False(ConfigStore.Load().AssistantSpeechMuted);
        await vm.SpeechRun;
        Assert.Empty(heard);
        assistant.Answer = (_, _) => Task.FromResult("""{"summary":"Testerna gick igenom.","spokenSummary":"The tests passed."}""");
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        await vm.SpeechRun;
        Assert.Contains("spokenSummary", assistant.Requests[^1].Instruction);
        Assert.Equal([("The tests passed.", "en")], heard);
        Assert.Equal((true, "en", "female", 140.0), (vm.AssistantReadAloud, vm.SpeechLanguage.Id, vm.SpeechGender.Id, vm.SpeechVolume));
    }

    [Fact]
    public async Task MutingRespectsTheSettingsReadAloudChoiceAndAnotherInstance()
    {
        // #732: read-aloud never turned on stays off; muting does not turn it on, and the Settings sample still plays when asked for.
        var (vm, _) = Setup(notifications: false);
        Assert.False(vm.AssistantReadAloud);
        Assert.False(vm.AssistantSpeechMuted);
        List<string> heard = [];
        vm.Speak = (text, _, _) => { heard.Add(text); return Task.FromResult(SpeechResult.Spoken); };
        vm.ToggleSpeechMute();
        Assert.False(vm.AssistantReadAloud);
        vm.MonitorEvent();
        await TickAsync(vm);
        await vm.SpeechRun;
        Assert.Empty(heard);
        vm.PreviewSpeech();
        await vm.SpeechRun;
        Assert.Single(heard);

        // Turning read-aloud on in Settings means the user wants to hear it: the mute ends.
        vm.AssistantReadAloud = true;
        Assert.False(vm.AssistantSpeechMuted);
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        await vm.SpeechRun;
        Assert.Equal(2, heard.Count);

        // A mute saved by another instance is taken over at the next save and stops what is being read.
        vm.Save();
        CancellationToken token = default;
        var gate = new TaskCompletionSource<SpeechResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.Speak = (_, _, ct) => { token = ct; return gate.Task; };
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        Assert.False(vm.SpeechRun.IsCompleted);
        var disk = ConfigStore.Load();
        disk.AssistantSpeechMuted = true;
        ConfigStore.Save(disk);
        vm.Save();
        Assert.True(vm.AssistantSpeechMuted);
        Assert.True(token.IsCancellationRequested);
        gate.SetResult(SpeechResult.Spoken);
        await vm.SpeechRun;
        Assert.True(vm.AssistantReadAloud);
    }

    [Fact]
    public async Task OffMeansNoRunNoContextAndNoAssistantCall()
    {
        var (vm, assistant) = Setup(monitor: false);
        var read = 0;
        vm.MonitorScreen = (_, _) => { read++; return []; };
        var atlas = vm.Tabs[0];
        // Every kind of event, and two hours of working tabs.
        vm.UpdateChannel(atlas, Question(1));
        vm.NoticeIdle(atlas, TabState.Running, Activity.Busy, TabChannelState.Empty, _now);
        vm.NoticeIdle(atlas, TabState.Running, Activity.Idle, TabChannelState.Empty, _now.AddSeconds(1));
        vm.NoticeIdle(atlas, TabState.Running, Activity.Idle, TabChannelState.Empty, _now.AddSeconds(30));
        vm.MonitorEvent();
        for (var i = 0; i < 24; i++) await TickAsync(vm, 5);
        Assert.Empty(assistant.Requests);
        Assert.Equal(0, read);
        Assert.False(vm.MonitorScheduleState.Pending);
        Assert.False(vm.ShowMonitorSummary);
        Assert.Equal(Loc.Get("monitor.status.off"), vm.MonitorStatusText);
    }

    [Fact]
    public async Task SwitchingOnRunsOnceWithTheChosenAgentAndAMaskedContext()
    {
        var (vm, assistant) = Setup(monitor: false);
        vm.AssistantMonitor = true;
        await TickAsync(vm);
        var request = Assert.Single(assistant.Requests);
        Assert.Equal("codex", request.Agent);
        Assert.Contains("### Flag ID 1\nTab: Atlas", request.Input);
        Assert.Contains("### Flag ID 2\nTab: Boreal", request.Input);
        Assert.Contains("State: working", request.Input);
        Assert.DoesNotContain("sk-ABC", request.Input);
        Assert.DoesNotContain("Atlas", request.Instruction);
        Assert.Contains("Swedish", request.Instruction);
        Assert.True(vm.ShowMonitorSummary);
        Assert.Equal("Allt går bra.", vm.MonitorSummary);
        Assert.Equal("kl. " + _now.ToLocalTime().ToString("HH:mm"), vm.MonitorSummaryTime);
        Assert.Equal(Loc.Format("monitor.status.last", _now.ToLocalTime().ToString("HH:mm")), vm.MonitorStatusText);
    }

    [Fact]
    public async Task EventsAreThrottledToOneRunPerTwoMinutes()
    {
        var (vm, assistant) = Setup();
        vm.UpdateChannel(vm.Tabs[0], Question(1));
        await TickAsync(vm);
        Assert.Single(assistant.Requests);
        vm.UpdateChannel(vm.Tabs[1], Question(2));
        await TickAsync(vm, 0.5);
        await TickAsync(vm, 1);
        Assert.Single(assistant.Requests);
        await TickAsync(vm, 0.5);
        Assert.Equal(2, assistant.Requests.Count);
        await TickAsync(vm, 5);
        Assert.Equal(2, assistant.Requests.Count);
        // Ten minutes after the last run, with tabs still working: the interval run.
        await TickAsync(vm, 5);
        Assert.Equal(3, assistant.Requests.Count);
    }

    [Fact]
    public async Task ARunNeverStartsWhileAnotherIsUnderWay()
    {
        var (vm, assistant) = Setup();
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        assistant.Answer = (_, _) => gate.Task;
        vm.MonitorEvent();
        vm.MonitorTick();
        var first = vm.MonitorRun;
        for (var i = 0; i < 5; i++) { vm.MonitorEvent(); _now = _now.AddMinutes(3); vm.MonitorTick(); }
        Assert.Same(first, vm.MonitorRun);
        Assert.Equal(Loc.Get("monitor.status.running"), vm.MonitorStatusText);
        gate.SetResult("{\"summary\": \"Klart.\"}");
        await first;
        Assert.Single(assistant.Requests);
        // The events during the run became one more run.
        assistant.Answer = (_, _) => Task.FromResult("{\"summary\": \"Igen.\"}");
        await TickAsync(vm);
        await TickAsync(vm, 3);
        Assert.Equal(2, assistant.Requests.Count);
        Assert.Equal("Igen.", vm.MonitorSummary);
    }

    [Theory]
    [InlineData("""{"summary":"Ska vi publicera?","spokenSummary":"Shall we release?"}""")]
    [InlineData("""{"summary":"Atlas väntar på ditt svar.","spokenSummary":"Atlas needs your input."}""")]
    [InlineData("""{"summary":"Atlas har en fråga."}""")]
    [InlineData("""{"summary":"Atlas vill veta vilken gren som ska användas."}""")]
    [InlineData("""{"summary":"Atlas is asking for your decision."}""")]
    [InlineData("""{"summary":"Atlas is awaiting approval."}""")]
    [InlineData("""{"summary":"Atlas väntar på ditt godkännande."}""")]
    public async Task ScreenHistoryAndModelProseCannotInventQuestionsOrSpokenRequests(string response)
    {
        var (vm, assistant) = Setup();
        vm.SetMonitorTerminal(true);
        var atlas = vm.Tabs[0];
        atlas.SetState(TabState.Running, null, activity: Activity.Idle);
        atlas.SetChannel(Question(1) with { Open = [new("expired", "Publicera?", [], true, 1, 2)] });
        vm.MonitorScreen = (_, _) => ["Example: Should we publish?", "No", "Ready"];
        vm.AssistantReadAloud = true;
        vm.SpeechLanguage = new("en");
        var heard = new List<string>();
        vm.Speak = (text, _, _) => { heard.Add(text); return Task.FromResult(SpeechResult.Spoken); };
        assistant.Answer = (_, _) => Task.FromResult(response);
        Assert.True(vm.RefreshMonitor());
        await vm.MonitorRun;
        await vm.SpeechRun;
        Assert.DoesNotContain("Open question:", assistant.Requests.Single().Input);
        Assert.False(vm.MonitorSummaryExpanded);
        Assert.Empty(vm.MonitorFlagRows);
        Assert.Empty(_notified);
        Assert.Empty(heard);
        Assert.Null(vm.MonitorSummary);
        Assert.True(vm.RefreshMonitor());
        await vm.MonitorRun;
        Assert.DoesNotContain("Previous summary: Atlas väntar", assistant.Requests.Last().Input);
    }

    [Fact]
    public async Task CleanUpdatesProblemsAndHistorySurviveSpuriousQuestionClaims()
    {
        var (vm, assistant) = Setup();
        vm.AssistantReadAloud = true;
        vm.SpeechLanguage = new("en");
        var heard = new List<string>();
        vm.Speak = (text, _, _) => { heard.Add(text); return Task.FromResult(SpeechResult.Spoken); };
        assistant.Answer = (_, _) => Task.FromResult("""
            {"summary":"Booster har rättat felaktiga frågor. Vill du publicera?", "spokenSummary":"Atlas is awaiting approval.",
              "flags":[{"tab":1,"kind":"question","reason":"Publicera?"},
                       {"tab":2,"kind":"problem","reason":"Approval tests failed.","spokenReason":"The approval tests failed."}]}
            """);
        Assert.True(vm.RefreshMonitor());
        await vm.MonitorRun;
        await vm.SpeechRun;
        Assert.Equal("Booster har rättat felaktiga frågor.", vm.MonitorSummary);
        Assert.Equal(["The approval tests failed."], heard);
        Assert.Equal("Approval tests failed.", Assert.Single(vm.MonitorFlagRows).Reason);
        assistant.Answer = (_, _) => Task.FromResult("""
            {"summary":"Atlas väntar på svar.","flags":[{"tab":1,"kind":"problem","reason":"Atlas behöver ett besked."}]}
            """);
        Assert.True(vm.RefreshMonitor());
        await vm.MonitorRun;
        Assert.Empty(vm.MonitorFlagRows);
        Assert.True(vm.RefreshMonitor());
        await vm.MonitorRun;
        Assert.Contains("Booster har rättat felaktiga frågor.", assistant.Requests.Last().Input);
        Assert.DoesNotContain("Atlas väntar på svar.", assistant.Requests.Last().Input);
        Assert.Single(heard);
    }

    [Fact]
    public async Task AnsweringARealQuestionStopsItsSpeechAndKeepsTheSameTabsProblem()
    {
        var (vm, assistant) = Setup();
        vm.SetMonitorTerminal(true);
        var atlas = vm.Tabs[0];
        atlas.SetChannel(Question(42) with { Open = [new("real", "Använd sk-ABCDEFGHIJKLMNOPQRSTUV?", [], true, 42)] });
        vm.AssistantReadAloud = true;
        vm.SpeechLanguage = new("sv");
        var heard = new List<string>();
        vm.Speak = async (text, _, cancel) =>
        {
            heard.Add(text);
            if (text.Contains("Använd")) await Task.Delay(Timeout.Infinite, cancel);
            return SpeechResult.Spoken;
        };
        assistant.Answer = (_, _) => Task.FromResult("""
            {"summary":"Klart.","flags":[{"tab":1,"kind":"question","reason":"Påhittad?"},
                {"tab":1,"kind":"problem","reason":"Bygget misslyckades."}]}
            """);
        Assert.True(vm.RefreshMonitor());
        await vm.MonitorRun;
        Assert.False(vm.MonitorSummaryExpanded);
        Assert.Equal(2, vm.MonitorFlagRows.Count);
        Assert.Contains("[redacted]", atlas.MonitorFlag!.Reason);
        Assert.DoesNotContain("ABCDEFGHIJKLMNOP", heard.Last());
        Assert.False(vm.SpeechRun.IsCompleted);
        atlas.AnsweredByUser();
        await vm.SpeechRun.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.False(vm.MonitorSummaryExpanded);
        Assert.Equal("Bygget misslyckades.", Assert.Single(vm.MonitorFlagRows).Reason);
        Assert.Equal(MonitorFlagKind.Problem, atlas.MonitorFlag!.Kind);
    }

    [Fact]
    public async Task ANewSessionCannotReuseAQuestionStillInTheLastPoll()
    {
        var (vm, assistant) = Setup();
        var tab = vm.Tabs[0];
        tab.SetChannel(Question(42));
        assistant.Answer = (_, _) => Task.FromResult("""{"summary":"Klart."}""");
        Assert.True(vm.RefreshMonitor());
        await vm.MonitorRun;
        Assert.True(tab.HasMonitorFlag);
        tab.Session = new TabSession(Path.Combine(_root, "replacement"), DateTime.Now);
        Assert.False(tab.HasMonitorFlag);
        Assert.True(vm.RefreshMonitor());
        await vm.MonitorRun;
        Assert.DoesNotContain("Open question:", assistant.Requests.Last().Input);
        Assert.False(tab.HasMonitorFlag);
        tab.SetChannel(Question(44));
        Assert.True(vm.RefreshMonitor());
        await vm.MonitorRun;
        Assert.True(tab.HasMonitorFlag);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QuestionsFollowOnlyTheLiveChannelOrApprovalAndDisappearIndependently(bool terminal)
    {
        var (vm, assistant) = Setup();
        vm.SetMonitorTerminal(terminal);
        var (atlas, boreal) = (vm.Tabs[0], vm.Tabs[1]);
        atlas.SetChannel(Question(10));
        boreal.SetApproval(12, "Allow Bash");
        assistant.Answer = (_, _) => Task.FromResult("""{"summary":"Ny status.","flags":[{"tab":1,"kind":"question","reason":"Invented?"}]}""");
        Assert.True(vm.RefreshMonitor());
        await vm.MonitorRun;
        Assert.False(vm.MonitorSummaryExpanded);
        Assert.Equal("Vilken gren?", atlas.MonitorFlag!.Reason);
        Assert.Contains("Allow Bash", boreal.MonitorFlag!.Reason);
        Assert.True(vm.ShowMonitorStrip);
        vm.MonitorSummaryHover(true);
        Assert.True(vm.MonitorSummaryExpanded);
        vm.MonitorSummaryHover(false);
        Assert.False(vm.MonitorSummaryExpanded);
        atlas.SetChannel(TabChannelState.Empty);
        Assert.Same(boreal, Assert.Single(vm.MonitorFlagRows).Tab);
        Assert.False(vm.MonitorSummaryExpanded);
        boreal.SetApproval(null, null);
        Assert.Empty(vm.MonitorFlagRows);
        Assert.False(vm.MonitorSummaryExpanded);
        vm.TabStatusChannel = false;
        atlas.SetChannel(Question(20));
        boreal.SetApproval(22, "Allow Read");
        Assert.True(vm.RefreshMonitor());
        await vm.MonitorRun;
        Assert.Same(boreal, Assert.Single(vm.MonitorFlagRows).Tab);
        Assert.False(vm.MonitorSummaryExpanded);
        boreal.SetCloseProgress("Closing");
        Assert.Empty(vm.MonitorFlagRows);
        Assert.False(boreal.HasMonitorFlag);
    }

    [Theory]
    [InlineData("answer")]
    [InlineData("cancel")]
    [InlineData("replace")]
    public async Task LateFirstSummaryCannotResurrectAnOldPrompt(string action)
    {
        var (vm, assistant) = Setup();
        var tab = vm.Tabs[0];
        tab.SetChannel(Question(42));
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        assistant.Answer = (_, _) => gate.Task;
        Assert.True(vm.RefreshMonitor());
        if (action == "answer") tab.AnsweredByUser();
        else tab.SetChannel(action == "cancel" ? TabChannelState.Empty : Question(43));
        gate.SetResult("""{"summary":"Vilken gren?","flags":[{"tab":1,"kind":"question","reason":"Vilken gren?"},{"tab":2,"kind":"problem","reason":"Build failed."}]}""");
        await vm.MonitorRun;
        Assert.Null(tab.MonitorFlag);
        Assert.DoesNotContain("gren", vm.MonitorSummary);
        Assert.Equal("Build failed.", Assert.Single(vm.MonitorFlagRows).Reason);
        Assert.Equal("Något verkar fel i Boreal", Assert.Single(_notified).Title);
    }

    [Fact]
    public async Task AFlagMarksTheTabAndNotifiesOnceNotTwiceInARow()
    {
        var (vm, assistant) = Setup();
        string Flag(string kind) => "{\"summary\": \"S\", \"flags\": [{\"tab\": 2, \"kind\": \"" + kind + "\", \"reason\": \"Bygget misslyckades.\"}]}";
        vm.Tabs[1].SetChannel(Question(42));
        assistant.Answer = (_, _) => Task.FromResult("""{"summary":"S"}""");
        vm.MonitorEvent();
        await TickAsync(vm);
        var boreal = vm.Tabs[1];
        Assert.False(vm.Tabs[0].HasMonitorFlag);
        Assert.True(boreal.HasMonitorFlag);
        Assert.Contains("Vilken gren?", boreal.MonitorFlagTip);
        Assert.Equal([("Boreal behöver ditt svar", "AI-övervakningen: Vilken gren?")], _notified);
        // The same flag in the next run: the marker stays, no second notification.
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        Assert.True(boreal.HasMonitorFlag);
        Assert.Single(_notified);
        // A different kind is a new thing to flag.
        boreal.SetChannel(TabChannelState.Empty);
        assistant.Answer = (_, _) => Task.FromResult(Flag("problem"));
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        Assert.Equal(2, _notified.Count);
        Assert.Equal("Något verkar fel i Boreal", _notified[^1].Title);
        // No flag: the marker goes; flagged again later notifies again.
        assistant.Answer = (_, _) => Task.FromResult("{\"summary\": \"S\", \"flags\": []}");
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        Assert.False(boreal.HasMonitorFlag);
        assistant.Answer = (_, _) => Task.FromResult(Flag("problem"));
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        Assert.Equal(3, _notified.Count);
    }

    private static string Flags(params (int Tab, string Kind)[] flags) => "{\"summary\": \"S\", \"flags\": ["
        + string.Join(", ", flags.Select(f => "{\"tab\": " + f.Tab + ", \"kind\": \"" + f.Kind + "\", \"reason\": \"Skäl " + f.Tab + ".\"}")) + "]}";

    /// <summary>A run flags Atlas with a problem and Boreal with a question; both notify once.</summary>
    private async Task<(MainViewModel Vm, FakeAssistant Assistant)> FlaggedAsync()
    {
        var (vm, assistant) = Setup();
        vm.Tabs[1].SetChannel(Question(5000));
        assistant.Answer = (_, _) => Task.FromResult(Flags((1, "problem")));
        vm.MonitorEvent();
        await TickAsync(vm);
        Assert.Equal(MonitorFlagKind.Problem, vm.Tabs[0].MonitorFlag?.Kind);
        Assert.Equal(MonitorFlagKind.Question, vm.Tabs[1].MonitorFlag?.Kind);
        Assert.Equal(2, _notified.Count);
        Assert.False(vm.MonitorScheduleState.Pending);
        return (vm, assistant);
    }

    /// <summary>#707: the answered question is gone from the tab, its tooltip and the notice's list; the problem flag stays.</summary>
    private static void AssertQuestionCleared(MainViewModel vm)
    {
        var boreal = vm.Tabs[1];
        Assert.False(boreal.HasMonitorFlag);
        Assert.Equal("", boreal.MonitorFlagTip);
        Assert.Equal("", boreal.MonitorFlagPaneTip);
        Assert.True(vm.Tabs[0].HasMonitorFlag);
        Assert.Equal([vm.Tabs[0]], vm.MonitorFlagRows.Select(r => r.Tab));
        Assert.True(vm.MonitorScheduleState.Pending);
    }

    /// <summary>
    /// A model repeating a question cannot revive a dismissed prompt. A genuinely new question notifies again.
    /// </summary>
    private async Task AssertRerunWithoutSecondNotificationAsync(MainViewModel vm, FakeAssistant assistant)
    {
        assistant.Answer = (_, _) => Task.FromResult(Flags((1, "problem"), (2, "question")));
        var requests = assistant.Requests.Count;
        await TickAsync(vm, 1);
        Assert.Equal(requests, assistant.Requests.Count);
        Assert.False(vm.Tabs[1].HasMonitorFlag);
        await TickAsync(vm, 1);
        Assert.Equal(requests + 1, assistant.Requests.Count);
        Assert.Null(vm.Tabs[1].MonitorFlag);
        Assert.DoesNotContain("Open question:", assistant.Requests.Last().Input);
        Assert.Equal(2, _notified.Count);
        assistant.Answer = (_, _) => Task.FromResult(Flags((1, "problem")));
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        Assert.False(vm.Tabs[1].HasMonitorFlag);
        vm.Tabs[1].SetChannel(Question(6000));
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        Assert.Equal(3, _notified.Count);
        Assert.Equal("Boreal behöver ditt svar", _notified[^1].Title);
    }

    private static void WriteMirror(TabViewModel tab)
    {
        var dir = tab.Session!.Directory;
        File.WriteAllText(Path.Combine(dir, tab.TrackId + ".log"), "1 start pid=42 starttime=1\n2 cli-start\n3 mirror-ready protocol=1\n4 ready\n");
        File.WriteAllText(Path.Combine(dir, TabMirror.ScreenFile(tab.TrackId!)), new MirrorHeader("s1", 0, 80, 24, false, null, 0).Format() + "\u001b[?2004hReady");
        tab.RefreshInputState(tab.Session.ReadLog(tab.TrackId!), DateTime.UtcNow);
    }

    [Fact]
    public async Task EnterInTheEmbeddedTerminalClearsTheQuestionAtOnceAndAsksForARun()
    {
        var (vm, assistant) = await FlaggedAsync();
        var (atlas, boreal) = (vm.Tabs[0], vm.Tabs[1]);
        WriteMirror(atlas);
        WriteMirror(boreal);
        using var problemView = new TerminalViewModel(atlas, () => atlas.Session!.Mirror(atlas.TrackId!));
        using var view = new TerminalViewModel(boreal, () => boreal.Session!.Mirror(boreal.TrackId!));
        Assert.True(SpinWait.SpinUntil(() => { view.Poll(); problemView.Poll(); return view.IsLive && problemView.IsLive; }, 5000));
        // Enter on the problem tab changes nothing: a problem flag follows the next run only.
        problemView.Send("ok");
        problemView.Send(TerminalKeys.Enter);
        Assert.Equal(MonitorFlagKind.Problem, atlas.MonitorFlag?.Kind);
        Assert.False(vm.MonitorScheduleState.Pending);
        // Typing is not an answer yet; Enter sends it.
        view.Send("main");
        view.Send(TerminalKeys.Escape + TerminalKeys.Enter);
        Assert.True(boreal.HasMonitorFlag);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);
        view.Send(TerminalKeys.Enter);
        AssertQuestionCleared(vm);
        Assert.Contains(nameof(MainViewModel.MonitorFlagRows), raised);
        await AssertRerunWithoutSecondNotificationAsync(vm, assistant);
    }

    [Fact]
    public Task ADictatedPromptSentToTheTabClearsTheQuestionAtOnceAndAsksForARun() => UiSession.RunAsync(async () =>
    {
        var (vm, assistant) = await FlaggedAsync();
        var boreal = vm.Tabs[1];
        WriteMirror(boreal);
        var recipient = vm.VoiceRecipientFor(boreal)!;
        Assert.True(recipient.IsValid());
        var input = Path.Combine(boreal.Session!.Directory, boreal.TrackId + ".term");
        var send = recipient.Send("Ta main.", CancellationToken.None);
        // The mirror's control file is taken as the tab's script would.
        for (var n = 0; n < 300 && !send.IsCompleted; n++) { ControlFileTaker.Take(input); await Task.Delay(10); }
        Assert.True(await send.WaitAsync(TimeSpan.FromSeconds(5)));
        AssertQuestionCleared(vm);
        await AssertRerunWithoutSecondNotificationAsync(vm, assistant);
    });

    [Fact]
    public async Task TheAgentWorkingAgainClearsTheQuestionAtOnceAndAsksForARun()
    {
        var (vm, assistant) = Setup();
        foreach (var tab in vm.Tabs) tab.SetState(TabState.Running, null, activity: Activity.Idle);
        vm.Tabs[1].SetChannel(Question(5000));
        assistant.Answer = (_, _) => Task.FromResult(Flags((1, "problem")));
        vm.MonitorEvent();
        await TickAsync(vm);
        var (atlas, boreal) = (vm.Tabs[0], vm.Tabs[1]);
        Assert.True(boreal.HasMonitorFlag);
        // Still waiting: the flag stays. The problem tab starting to work keeps its flag.
        boreal.SetState(TabState.Running, null, activity: Activity.Watching);
        atlas.SetState(TabState.Running, null, activity: Activity.Busy);
        Assert.True(boreal.HasMonitorFlag);
        Assert.True(atlas.HasMonitorFlag);
        Assert.False(vm.MonitorScheduleState.Pending);
        // An answer typed in Windows Terminal: the agent works again.
        boreal.SetState(TabState.Running, null, activity: Activity.Working);
        AssertQuestionCleared(vm);
        await AssertRerunWithoutSecondNotificationAsync(vm, assistant);
    }

    [Fact]
    public async Task AnAnswerDuringARunKeepsThatRunsStaleQuestionAwayAndTheNextRunDecides()
    {
        var (vm, assistant) = await FlaggedAsync();
        var boreal = vm.Tabs[1];
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        assistant.Answer = (_, _) => gate.Task;
        vm.MonitorEvent();
        _now = _now.AddMinutes(2);
        vm.MonitorTick();
        var run = vm.MonitorRun;
        Assert.Equal(Loc.Get("monitor.status.running"), vm.MonitorStatusText);
        Assert.False(run.IsCompleted);
        boreal.SetState(TabState.Running, null, activity: Activity.Idle);
        boreal.SetState(TabState.Running, null, activity: Activity.Busy);
        Assert.False(boreal.HasMonitorFlag);
        // The run under way read Boreal's screen before the answer: its question flag is stale and stays away, without a notification.
        gate.SetResult(Flags((1, "problem"), (2, "question")));
        await run;
        Assert.False(boreal.HasMonitorFlag);
        Assert.Equal(2, _notified.Count);
        Assert.True(vm.MonitorScheduleState.Pending);
        // The next run still cannot bring back the same question.
        assistant.Answer = (_, _) => Task.FromResult(Flags((1, "problem"), (2, "question")));
        await TickAsync(vm, 2);
        Assert.Null(boreal.MonitorFlag);
        Assert.Equal(2, _notified.Count);
    }

    /// <summary>
    /// #675: a run takes minutes. A tab restarted (a new session or track, or an in-place restart's new cli-start) or whose CLI ended
    /// while the assistant was asked is not the tab the answer describes: no marker and no notification, and its old marker goes.
    /// </summary>
    [Theory]
    [InlineData("session")]
    [InlineData("track")]
    [InlineData("cli-start")]
    [InlineData("exit")]
    [InlineData("exit-error")]
    public async Task ATabRestartedOrEndedDuringTheRunIsNotFlagged(string change)
    {
        var (vm, assistant) = Setup();
        var (atlas, boreal) = (vm.Tabs[0], vm.Tabs[1]);
        foreach (var tab in vm.Tabs) tab.RefreshInputState(TabLog.Parse("100 start pid=100 starttime=2\n1000 cli-start\n"), null);
        assistant.Answer = (_, _) => Task.FromResult("{\"summary\": \"S\", \"flags\": [{\"tab\": 1, \"kind\": \"problem\", \"reason\": \"Fel.\"}]}");
        vm.MonitorEvent();
        await TickAsync(vm);
        Assert.True(atlas.HasMonitorFlag);
        Assert.Single(_notified);
        atlas.SetChannel(Question(1500));
        boreal.SetChannel(Question(1500));

        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        assistant.Answer = (_, _) => { asked.TrySetResult(); return gate.Task; };
        vm.MonitorEvent();
        _now = _now.AddMinutes(2);
        vm.MonitorTick();
        var run = vm.MonitorRun;
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        switch (change)
        {
            case "session":
                // A relaunch in a new session: its track may well get the same id as before.
                var session = new TabSession(Path.Combine(_root, "sessions2"), DateTime.Now);
                atlas.Session = session;
                atlas.Track = session.NewTrack(statusChannel: true);
                break;
            case "track": atlas.Track = atlas.Session!.NewTrack(statusChannel: true); break;
            case "cli-start": atlas.RefreshInputState(TabLog.Parse("100 start pid=100 starttime=2\n1000 cli-start\n2000 cli-start\n"), null); break;
            case "exit": atlas.SetState(TabState.CliExited, 0); break;
            case "exit-error": atlas.SetState(TabState.CliExited, 1); break;
        }
        gate.SetResult("{\"summary\": \"Två frågor.\", \"flags\": [{\"tab\": 1, \"kind\": \"question\", \"reason\": \"Väntar på svar.\"}, {\"tab\": 2, \"kind\": \"question\", \"reason\": \"Vilken gren?\"}]}");
        await run;
        Assert.Equal("S", vm.MonitorSummary);
        Assert.False(atlas.HasMonitorFlag);
        Assert.True(boreal.HasMonitorFlag);
        Assert.Equal(2, _notified.Count);
        Assert.Equal(("Boreal behöver ditt svar", "AI-övervakningen: Vilken gren?"), _notified[^1]);
        Assert.DoesNotContain(_notified, n => n.Title.Contains("Atlas") && n.Body == "AI-övervakningen: Vilken gren?");
    }

    [Fact]
    public async Task AnUnchangedTabIsStillFlaggedAfterARunThatTookMinutes()
    {
        var (vm, assistant) = Setup();
        foreach (var tab in vm.Tabs) tab.RefreshInputState(TabLog.Parse("100 start pid=100 starttime=2\n1000 cli-start\n"), null);
        vm.Tabs[0].SetChannel(Question(1400));
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        assistant.Answer = (_, _) => { asked.TrySetResult(); return gate.Task; };
        vm.MonitorEvent();
        vm.MonitorTick();
        var run = vm.MonitorRun;
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        // The poll goes on meanwhile: the same CLI's log, read again, and its activity changing are not a restart.
        vm.Tabs[0].RefreshInputState(TabLog.Parse("100 start pid=100 starttime=2\n1000 cli-start\n1500 idle\n"), null);
        vm.Tabs[0].SetState(TabState.Running, null, activity: Activity.Idle);
        _now = _now.AddMinutes(3);
        gate.SetResult("{\"summary\": \"S\", \"flags\": [{\"tab\": 1, \"kind\": \"question\", \"reason\": \"Väntar på svar.\"}]}");
        await run;
        Assert.True(vm.Tabs[0].HasMonitorFlag);
        Assert.Equal([("Atlas behöver ditt svar", "AI-övervakningen: Vilken gren?")], _notified);
    }

    /// <summary>#675: the context describes at most MaxTabs tabs; a flag on a later tab number is ignored, not put on a tab never described.</summary>
    [Fact]
    public async Task AFlagOnATabBeyondTheContextIsIgnored()
    {
        var (vm, assistant) = Setup(tabs: MonitorContext.MaxTabs + 2);
        assistant.Answer = (_, _) => Task.FromResult("{\"summary\": \"S\", \"flags\": [{\"tab\": " + MonitorContext.MaxTabs + ", \"kind\": \"problem\", \"reason\": \"Fel.\"}, "
            + "{\"tab\": " + (MonitorContext.MaxTabs + 1) + ", \"kind\": \"problem\", \"reason\": \"Fel.\"}, {\"tab\": " + (MonitorContext.MaxTabs + 2) + ", \"kind\": \"question\", \"reason\": \"Svar?\"}]}");
        vm.MonitorEvent();
        await TickAsync(vm);
        var input = Assert.Single(assistant.Requests).Input;
        Assert.Contains("### Flag ID " + MonitorContext.MaxTabs + "\n", input);
        Assert.DoesNotContain("### Flag ID " + (MonitorContext.MaxTabs + 1) + "\n", input);
        Assert.True(vm.Tabs[MonitorContext.MaxTabs - 1].HasMonitorFlag);
        Assert.Equal([MonitorContext.MaxTabs - 1], vm.Tabs.Select((t, i) => (t, i)).Where(x => x.t.HasMonitorFlag).Select(x => x.i));
        Assert.Single(_notified);
    }

    [Fact]
    public async Task NotificationsOffStillMarksTheTabButShowsNothing()
    {
        var (vm, assistant) = Setup(notifications: false);
        assistant.Answer = (_, _) => Task.FromResult("{\"summary\": \"S\", \"flags\": [{\"tab\": 1, \"kind\": \"problem\", \"reason\": \"Fel.\"}]}");
        vm.MonitorEvent();
        await TickAsync(vm);
        Assert.True(vm.Tabs[0].HasMonitorFlag);
        Assert.Empty(_notified);
    }

    [Fact]
    public async Task AnInvalidAnswerIsIgnoredAndTheStatusSaysSo()
    {
        var (vm, assistant) = Setup();
        vm.MonitorEvent();
        await TickAsync(vm);
        assistant.Answer = (_, _) => Task.FromResult("I could not do that, sorry.");
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        Assert.Equal("Allt går bra.", vm.MonitorSummary);
        Assert.True(vm.MonitorHasError);
        Assert.EndsWith(Loc.Get("monitor.error.answer"), vm.MonitorStatusText);
    }

    [Fact]
    public async Task AMissingCliIsShownInTheStatusAndTheNextRunCanSucceed()
    {
        var (vm, assistant) = Setup();
        assistant.Answer = (_, _) => throw new AssistantException("missing");
        vm.MonitorEvent();
        await TickAsync(vm);
        Assert.Null(vm.MonitorSummary);
        Assert.False(vm.ShowMonitorSummary);
        Assert.Equal(Loc.Format("monitor.status.failed", _now.ToLocalTime().ToString("HH:mm"), Loc.Get("monitor.error.missing")), vm.MonitorStatusText);
        assistant.Answer = (_, _) => Task.FromResult("{\"summary\": \"OK\"}");
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        Assert.False(vm.MonitorHasError);
        Assert.Equal("OK", vm.MonitorSummary);
    }

    /// <summary>
    /// #673: the saved assistant account was removed under Konton. Monitoring must not fall back to the agent's default account:
    /// no tab is read, the assistant is not asked and the status in Settings → AI assistance shows the account error.
    /// </summary>
    [Fact]
    public async Task ARemovedAssistantAccountStopsTheRunAndTheStatusShowsTheAccountError()
    {
        var work = new AgentAccount { Id = "work", Agent = "codex", Name = "Work", Directory = "~/.codex-work" };
        var (vm, assistant) = Setup(account: work);
        var read = 0;
        var screen = vm.MonitorScreen;
        vm.MonitorScreen = (session, id) => { read++; return screen(session, id); };
        vm.MonitorEvent();
        await TickAsync(vm);
        Assert.EndsWith(".codex-work", Assert.Single(assistant.Requests).AccountDirectory);
        Assert.Equal(2, read);

        vm.RemoveAccount(work);
        Assert.False(vm.AssistantAccountAvailable);
        Assert.Throws<AssistantException>(() => vm.AssistantRequestFor("Instruction", "Input"));
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        Assert.Single(assistant.Requests);
        Assert.Equal(2, read);
        Assert.True(vm.MonitorHasError);
        Assert.Equal(Loc.Format("monitor.status.failed", _now.ToLocalTime().ToString("HH:mm"), Loc.Get("monitor.error.account")), vm.MonitorStatusText);
        // The earlier summary stays, as after any failed run; later runs keep failing without asking the assistant.
        Assert.Equal("Allt går bra.", vm.MonitorSummary);
        await TickAsync(vm, 10);
        Assert.Single(assistant.Requests);
        Assert.True(vm.MonitorHasError);

        // The default account chosen again in the picker: the next run asks the assistant with no account directory.
        vm.SetAssistantSelection(new("codex", "", Catalog.StandardModel, Catalog.StandardEffort));
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        Assert.Equal("", assistant.Requests[^1].AccountDirectory);
        Assert.Equal(2, assistant.Requests.Count);
        Assert.False(vm.MonitorHasError);
    }

    [Fact]
    public async Task SwitchingOffStopsTheRunAndClearsTheSummaryAndMarkers()
    {
        var (vm, assistant) = Setup();
        assistant.Answer = (_, _) => Task.FromResult("{\"summary\": \"S\", \"flags\": [{\"tab\": 1, \"kind\": \"problem\", \"reason\": \"Fel.\"}]}");
        vm.MonitorEvent();
        await TickAsync(vm);
        Assert.True(vm.Tabs[0].HasMonitorFlag);
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        assistant.Answer = async (_, token) =>
        {
            using var _r = token.Register(() => cancelled.TrySetResult());
            asked.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return "";
        };
        vm.MonitorEvent();
        _now = _now.AddMinutes(2);
        vm.MonitorTick();
        // The run builds its context off the UI thread first: switch off only once the assistant is really asked (#666, a race on Windows CI).
        await asked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        vm.AssistantMonitor = false;
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await vm.MonitorRun;
        Assert.False(vm.ShowMonitorSummary);
        Assert.Null(vm.MonitorSummary);
        Assert.False(vm.Tabs[0].HasMonitorFlag);
        // Off: nothing more runs, whatever happens.
        vm.MonitorEvent();
        for (var i = 0; i < 6; i++) await TickAsync(vm, 10);
        Assert.Equal(2, assistant.Requests.Count);
    }

    [Fact]
    public async Task OnlyRunningAiTabsAreDescribed()
    {
        var (vm, assistant) = Setup();
        vm.Tabs[1].SetState(TabState.Closed, null);
        vm.MonitorEvent();
        await TickAsync(vm);
        Assert.DoesNotContain("Boreal", Assert.Single(assistant.Requests).Input);
        // No tab to describe: the event waits, nothing is asked.
        vm.Tabs[0].SetState(TabState.Closed, null);
        vm.MonitorEvent();
        await TickAsync(vm, 5);
        Assert.Single(assistant.Requests);
    }

    [Fact]
    public void TheIntervalAndTheLineAreSettingsThatAreSaved()
    {
        var (vm, _) = Setup();
        Assert.Equal(10, vm.MonitorInterval!.Minutes);
        Assert.Equal(TimeSpan.FromMinutes(10), vm.MonitorScheduleState.Interval);
        vm.MonitorInterval = vm.MonitorIntervals.Single(c => c.Minutes == 30);
        Assert.Equal(TimeSpan.FromMinutes(30), vm.MonitorScheduleState.Interval);
        Assert.Equal("30 minuter", vm.MonitorInterval.Name);
        vm.AssistantMonitorLine = false;
        vm.Save();
        var saved = ConfigStore.Load();
        Assert.Equal((30, false), (saved.AssistantMonitorMinutes, saved.AssistantMonitorLine));
        Assert.Equal(10, ConfigStore.Parse("{\"AssistantMonitorMinutes\": 7}")!.AssistantMonitorMinutes);
        Assert.True(new AppConfig().AssistantMonitorLine);
    }

    [Fact]
    public async Task TheSavedIntervalAppliesFromTheStart()
    {
        // #674: a restart with 60 minutes saved runs every 60 minutes, not at the 10-minute default.
        var (vm, assistant) = Setup(minutes: 60);
        Assert.Equal(TimeSpan.FromMinutes(60), vm.MonitorScheduleState.Interval);
        Assert.Equal(60, vm.MonitorInterval!.Minutes);
        await TickAsync(vm);
        await TickAsync(vm, 10);
        await TickAsync(vm, 49);
        Assert.Empty(assistant.Requests);
        await TickAsync(vm, 1);
        Assert.Single(assistant.Requests);
    }

    [Fact]
    public async Task AnotherInstanceSwitchingOffClearsTheSummaryAndMarkersAndSwitchingOnRunsAgain()
    {
        var (vm, assistant) = Setup();
        vm.Save();
        assistant.Answer = (_, _) => Task.FromResult("{\"summary\": \"S\", \"flags\": [{\"tab\": 1, \"kind\": \"problem\", \"reason\": \"Fel.\"}]}");
        vm.MonitorEvent();
        await TickAsync(vm);
        Assert.True(vm.ShowMonitorSummary);
        Assert.True(vm.Tabs[0].HasMonitorFlag);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        // #674: another instance switches monitoring off; this one takes it over at its next save, as if switched off here.
        var disk = ConfigStore.Load();
        disk.AssistantMonitor = false;
        ConfigStore.Save(disk);
        vm.Save();
        Assert.False(vm.AssistantMonitor);
        Assert.Null(vm.MonitorSummary);
        Assert.False(vm.ShowMonitorSummary);
        Assert.False(vm.Tabs[0].HasMonitorFlag);
        Assert.Equal(Loc.Get("monitor.status.off"), vm.MonitorStatusText);
        Assert.Contains(nameof(MainViewModel.AssistantMonitor), changed);
        Assert.Contains(nameof(MainViewModel.ShowMonitorSummary), changed);
        Assert.Contains(nameof(MainViewModel.MonitorStatusText), changed);
        vm.MonitorEvent();
        for (var i = 0; i < 3; i++) await TickAsync(vm, 10);
        Assert.Single(assistant.Requests);

        // Switched on again elsewhere: a first run soon, as when switched on here.
        disk = ConfigStore.Load();
        disk.AssistantMonitor = true;
        ConfigStore.Save(disk);
        vm.Save();
        Assert.True(vm.MonitorScheduleState.Pending);
        await TickAsync(vm);
        Assert.Equal(2, assistant.Requests.Count);
        Assert.True(vm.ShowMonitorSummary);
    }

    [Fact]
    public async Task AnotherInstancesIntervalAndLineAreAppliedAndShown()
    {
        var (vm, assistant) = Setup();
        vm.Save();
        vm.MonitorEvent();
        await TickAsync(vm);
        Assert.True(vm.ShowMonitorSummary);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        // #674: another instance changes the interval and turns the notices off; monitoring stays on and keeps its summary,
        // and the notice that shows stays until its time is up (#678: the setting only stops new ones).
        var disk = ConfigStore.Load();
        disk.AssistantMonitorMinutes = 60;
        disk.AssistantMonitorLine = false;
        ConfigStore.Save(disk);
        vm.Save();
        Assert.Equal(TimeSpan.FromMinutes(60), vm.MonitorScheduleState.Interval);
        Assert.Equal(60, vm.MonitorInterval!.Minutes);
        Assert.False(vm.AssistantMonitorLine);
        Assert.True(vm.HasMonitorSummary);
        Assert.Equal("Allt går bra.", vm.MonitorSummary);
        Assert.False(vm.MonitorScheduleState.Pending);
        foreach (var name in new[] { nameof(MainViewModel.MonitorInterval), nameof(MainViewModel.AssistantMonitorLine), nameof(MainViewModel.MonitorStatusText) })
            Assert.Contains(name, changed);
        Assert.Single(assistant.Requests);
    }

    // #678: the notice, on a test clock. A run's summary shows by itself for 6 s + 45 ms a character, 8 s to 25 s.

    private async Task<MainViewModel> SummaryAsync(string summary = "Allt går bra.", bool line = true)
    {
        var (vm, assistant) = Setup();
        vm.AssistantMonitorLine = line;
        assistant.Answer = (_, _) => Task.FromResult("{\"summary\": \"" + summary + "\", \"flags\": []}");
        vm.MonitorEvent();
        await TickAsync(vm);
        return vm;
    }

    private void After(MainViewModel vm, double seconds)
    {
        _now = _now.AddSeconds(seconds);
        vm.MonitorToastTick();
    }

    [Theory]
    [InlineData(0, 8)]
    [InlineData(40, 8)]
    [InlineData(100, 10.5)]
    [InlineData(300, 19.5)]
    [InlineData(400, 24)]
    [InlineData(1000, 25)]
    public void TheNoticeStaysLongerForALongerText(int length, double seconds) =>
        Assert.Equal(TimeSpan.FromSeconds(seconds), MainViewModel.MonitorToastDuration(new string('s', length)));

    [Fact]
    public async Task ANewSummaryShowsAsANoticeUntilItsTimeIsUp()
    {
        var vm = await SummaryAsync(new string('s', 300));
        Assert.True(vm.ShowMonitorSummary);
        Assert.False(vm.MonitorSummaryPinned);
        Assert.True(vm.HasMonitorSummary);
        After(vm, 19);
        Assert.True(vm.ShowMonitorSummary);
        After(vm, 0.5);
        Assert.False(vm.ShowMonitorSummary);
        // The summary and its button stay; only the notice went.
        Assert.True(vm.HasMonitorSummary);
        Assert.Equal(new string('s', 300), vm.MonitorSummary);
    }

    [Fact]
    public async Task TheNoticeWaitsWhileThePointerIsOverItAndThenGetsWhatWasLeftOrThreeSeconds()
    {
        var vm = await SummaryAsync(); // 8 s
        After(vm, 2);
        vm.MonitorSummaryHover(true);
        After(vm, 600);
        Assert.True(vm.ShowMonitorSummary);
        // 6 s were left when the pointer came.
        vm.MonitorSummaryHover(false);
        After(vm, 5.5);
        Assert.True(vm.ShowMonitorSummary);
        After(vm, 0.5);
        Assert.False(vm.ShowMonitorSummary);

        // Hovered with half a second left: three seconds more after it leaves.
        vm.ShowMonitorSummary = false;
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        Assert.True(vm.ShowMonitorSummary);
        After(vm, 7.5);
        vm.MonitorSummaryHover(true);
        After(vm, 30);
        vm.MonitorSummaryHover(false);
        After(vm, 2.5);
        Assert.True(vm.ShowMonitorSummary);
        After(vm, 0.5);
        Assert.False(vm.ShowMonitorSummary);
    }

    [Fact]
    public async Task CloseHidesOnlyTheNoticeAndTheButtonShowsItPinnedOrHidesIt()
    {
        var vm = await SummaryAsync();
        var status = vm.Status;
        vm.CloseMonitorSummary();
        Assert.False(vm.ShowMonitorSummary);
        // No setting changes and nothing is said about it.
        Assert.True(vm.AssistantMonitorLine);
        Assert.Equal(status, vm.Status);
        Assert.True(vm.HasMonitorSummary);
        Assert.Equal(Loc.Get("monitor.toast.button.show"), vm.MonitorSummaryButtonTip);

        vm.ToggleMonitorSummary();
        Assert.True(vm.ShowMonitorSummary);
        Assert.True(vm.MonitorSummaryPinned);
        Assert.Equal(Loc.Get("monitor.toast.button.hide"), vm.MonitorSummaryButtonTip);
        After(vm, 3600);
        Assert.True(vm.ShowMonitorSummary);
        vm.ToggleMonitorSummary();
        Assert.False(vm.ShowMonitorSummary);
        Assert.False(vm.MonitorSummaryPinned);

        // The button on a notice that came by itself hides it, and the next click shows it pinned.
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        Assert.True(vm.ShowMonitorSummary);
        vm.ToggleMonitorSummary();
        Assert.False(vm.ShowMonitorSummary);
        vm.ToggleMonitorSummary();
        Assert.True(vm.MonitorSummaryPinned);
        Assert.Equal(Loc.Format("monitor.toast.name", "Allt går bra.", _now.ToLocalTime().ToString("HH:mm")), vm.MonitorSummaryName);
    }

    [Fact]
    public async Task ANewSummaryWhilePinnedReplacesTheTextAndStaysPinned()
    {
        var (vm, assistant) = Setup();
        vm.MonitorEvent();
        await TickAsync(vm);
        vm.CloseMonitorSummary();
        vm.ToggleMonitorSummary();
        assistant.Answer = (_, _) => Task.FromResult("{\"summary\": \"Nytt läge.\", \"flags\": []}");
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        Assert.Equal("Nytt läge.", vm.MonitorSummary);
        Assert.True(vm.MonitorSummaryPinned);
        After(vm, 60);
        Assert.True(vm.ShowMonitorSummary);
    }

    [Fact]
    public async Task WithTheSettingOffNoNoticeComesByItselfButTheButtonShowsTheLatest()
    {
        var vm = await SummaryAsync(line: false);
        Assert.Equal("Allt går bra.", vm.MonitorSummary);
        Assert.False(vm.ShowMonitorSummary);
        Assert.True(vm.HasMonitorSummary);
        vm.ToggleMonitorSummary();
        Assert.True(vm.MonitorSummaryPinned);
        After(vm, 60);
        Assert.True(vm.ShowMonitorSummary);
    }

    [Fact]
    public async Task SwitchingMonitoringOffTakesTheNoticeAndTheButtonAway()
    {
        var vm = await SummaryAsync();
        vm.ToggleMonitorSummary();
        vm.ToggleMonitorSummary();
        Assert.True(vm.MonitorSummaryPinned);
        var changed = new List<string?>();
        vm.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        vm.AssistantMonitor = false;
        Assert.False(vm.ShowMonitorSummary);
        Assert.False(vm.MonitorSummaryPinned);
        Assert.False(vm.HasMonitorSummary);
        Assert.Contains(nameof(MainViewModel.ShowMonitorSummary), changed);
        Assert.Contains(nameof(MainViewModel.HasMonitorSummary), changed);
        // Nothing to show: the button cannot bring it back.
        vm.ToggleMonitorSummary();
        Assert.False(vm.ShowMonitorSummary);
        // Switched on again: no notice until a new summary.
        vm.AssistantMonitor = true;
        Assert.False(vm.ShowMonitorSummary);
    }

    [Fact]
    public async Task TheNoticeListsTheFlaggedTabsInTabOrderWithTheWholeReasonAndNoneWithoutFlags()
    {
        var (vm, assistant) = Setup(tabs: 3);
        vm.MonitorEvent();
        await TickAsync(vm);
        Assert.Empty(vm.MonitorFlagRows);
        Assert.False(vm.HasMonitorFlagRows);

        var reason = "Testerna faller med samma fel " + new string('x', 200) + ".";
        vm.Tabs[0].SetChannel(Question(42));
        // The answer names tab 3 before tab 1: the list follows the tabs' order.
        assistant.Answer = (_, _) => Task.FromResult("{\"summary\": \"S\", \"flags\": [{\"tab\": 3, \"kind\": \"problem\", \"reason\": \"" + reason
            + "\"}, {\"tab\": 1, \"kind\": \"question\", \"reason\": \"Vilken gren?\"}]}");
        vm.MonitorEvent();
        await TickAsync(vm, 2);
        Assert.True(vm.HasMonitorFlagRows);
        Assert.Collection(vm.MonitorFlagRows,
            r => Assert.Equal((vm.Tabs[0], false, "behöver ditt svar", "Atlas", "Vilken gren?"), (r.Tab, r.IsProblem, r.KindText, r.TabName, r.Reason)),
            r => Assert.Equal((vm.Tabs[2], true, "något verkar fel", "Tab3", reason), (r.Tab, r.IsProblem, r.KindText, r.TabName, r.Reason)));
        Assert.Equal("Atlas, behöver ditt svar: Vilken gren?", vm.MonitorFlagRows[0].AccessibleName);

        // Off: no list.
        vm.AssistantMonitor = false;
        Assert.Empty(vm.MonitorFlagRows);
        Assert.False(vm.HasMonitorFlagRows);
    }

    [Fact]
    public async Task TheListFollowsTheTabsWhenAFlaggedTabGoesOrItsFlagIsCleared()
    {
        var (vm, assistant) = Setup(tabs: 3);
        vm.Tabs[1].SetChannel(Question(42));
        assistant.Answer = (_, _) => Task.FromResult("{\"summary\": \"S\", \"flags\": [{\"tab\": 2, \"kind\": \"question\", \"reason\": \"A?\"}, "
            + "{\"tab\": 3, \"kind\": \"problem\", \"reason\": \"B.\"}]}");
        vm.MonitorEvent();
        await TickAsync(vm);
        vm.ToggleMonitorSummary();
        Assert.Equal(2, vm.MonitorFlagRows.Count);
        var raised = new List<string?>();
        vm.PropertyChanged += (_, e) => raised.Add(e.PropertyName);

        // A flagged tab leaves Tabs: its row goes, and the list says so.
        var boreal = vm.Tabs[1];
        vm.Tabs.Remove(boreal);
        Assert.DoesNotContain(vm.MonitorFlagRows, r => r.Tab == boreal);
        Assert.Contains(nameof(MainViewModel.MonitorFlagRows), raised);
        Assert.Contains(nameof(MainViewModel.HasMonitorFlagRows), raised);

        // A flag cleared outside a run: the last row goes and with it the list.
        raised.Clear();
        var third = Assert.Single(vm.MonitorFlagRows).Tab;
        third.SetMonitorFlag(null);
        Assert.Empty(vm.MonitorFlagRows);
        Assert.False(vm.HasMonitorFlagRows);
        Assert.Contains(nameof(MainViewModel.MonitorFlagRows), raised);
        Assert.Contains(nameof(MainViewModel.HasMonitorFlagRows), raised);

        // A closing tab has no row either.
        third.SetMonitorFlag(new MonitorFlag(2, MonitorFlagKind.Problem, "B."));
        Assert.Single(vm.MonitorFlagRows);
        raised.Clear();
        third.SetCloseProgress("…");
        Assert.Empty(vm.MonitorFlagRows);
        Assert.Contains(nameof(MainViewModel.MonitorFlagRows), raised);
    }

    [Fact]
    public void ASubtabsRowNamesItsProjectAndTheBadgeInAPaneShowsTheSummary()
    {
        var (vm, _) = Setup();
        var child = new TabViewModel(new TabConfig { Name = "Tester", Directory = "/srv/atlas" }, vm, 9) { Parent = vm.Tabs[0] };
        var row = new MonitorFlagRow(child, new MonitorFlag(1, MonitorFlagKind.Question, "Vilken gren?"));
        Assert.Equal("Atlas › Tester", row.TabName);
        child.SetMonitorFlag(new MonitorFlag(1, MonitorFlagKind.Problem, "Fel."));
        Assert.Equal(Loc.Format("monitor.flag.problem", "Fel.") + "\n" + Loc.Get("monitor.flag.show"), child.MonitorFlagPaneTip);
    }

    [Theory]
    [InlineData("sv", false, "Boreal behöver ditt svar", "AI-övervakningen: Vilken gren?")]
    [InlineData("sv", true, "Något verkar fel i Boreal", "AI-övervakningen: Vilken gren?")]
    [InlineData("en", false, "Boreal needs your answer", "AI monitoring: Vilken gren?")]
    [InlineData("en", true, "Something seems wrong in Boreal", "AI monitoring: Vilken gren?")]
    public void AFlagsNotificationNamesTheTabInTheTitleAndAiMonitoringAsItsSource(string language, bool problem, string title, string body)
    {
        Loc.Use(language);
        var (vm, _) = Setup();
        var flag = new MonitorFlag(2, problem ? MonitorFlagKind.Problem : MonitorFlagKind.Question, "Vilken gren?");
        Assert.Equal(title, MainViewModel.MonitorNotificationTitle(vm.Tabs[1], flag));
        Assert.Equal(body, MainViewModel.MonitorNotificationBody(flag));
    }

    // #708: the notice's Uppdatera button and the countdown.

    [Fact]
    public async Task TheRefreshButtonRunsAtOnceAlsoWithinTheGapAndNeverTwice()
    {
        var vm = await SummaryAsync();
        var assistant = (FakeAssistant)vm.MonitorAssistant;
        Assert.Single(assistant.Requests);
        // Only a minute after the run: the automatic schedule would wait, the button does not.
        _now = _now.AddMinutes(1);
        vm.MonitorTick();
        Assert.Single(assistant.Requests);
        var gate = new TaskCompletionSource<string>();
        assistant.Answer = (_, _) => gate.Task;
        Assert.True(vm.CanRefreshMonitor);
        Assert.True(vm.RefreshMonitor());
        // The context is composed off the UI thread before the assistant is asked.
        for (var i = 0; i < 500 && assistant.Requests.Count < 2; i++) await Task.Delay(10);
        Assert.Equal(2, assistant.Requests.Count);
        // While it runs the button is disabled and a second click, or a tick, starts nothing.
        Assert.False(vm.CanRefreshMonitor);
        Assert.True(vm.MonitorRunning);
        Assert.False(vm.RefreshMonitor());
        vm.MonitorTick();
        Assert.Equal(Loc.Get("monitor.toast.next.running"), vm.MonitorNextText);
        Assert.Equal(Loc.Get("monitor.toast.refresh.running"), vm.MonitorRefreshTip);
        gate.SetResult("{\"summary\": \"Ny.\", \"flags\": []}");
        await vm.MonitorRun;
        Assert.Equal("Ny.", vm.MonitorSummary);
        Assert.True(vm.CanRefreshMonitor);
        Assert.False(vm.MonitorRunning);
        Assert.Equal(2, assistant.Requests.Count);
    }

    [Fact]
    public async Task ARefreshThatFailsShowsTheErrorAsAnAutomaticRunDoes()
    {
        var vm = await SummaryAsync();
        var assistant = (FakeAssistant)vm.MonitorAssistant;
        assistant.Answer = (_, _) => throw new AssistantException("quota");
        Assert.True(vm.RefreshMonitor());
        await vm.MonitorRun;
        Assert.True(vm.MonitorHasError);
        Assert.Contains(Loc.Get("monitor.error.quota"), vm.MonitorStatusText);
    }

    [Fact]
    public void TheRefreshButtonDoesNothingWhileMonitoringIsOffOrNoTabCanBeDescribed()
    {
        var (off, assistantOff) = Setup(monitor: false);
        Assert.False(off.CanRefreshMonitor);
        Assert.False(off.RefreshMonitor());
        Assert.Empty(assistantOff.Requests);
        var (vm, assistant) = Setup();
        foreach (var tab in vm.Tabs) tab.SetState(TabState.Closed, null);
        Assert.False(vm.CanRefreshMonitor);
        Assert.False(vm.RefreshMonitor());
        Assert.Empty(assistant.Requests);
    }

    [Fact]
    public async Task TheCountdownReadsMinutesAndSecondsToTheNextAutomaticRun()
    {
        var vm = await SummaryAsync();
        // Run at 10:00:00, the tabs work: the next at 10:10:00.
        Assert.Equal("Nästa uppdatering om 10:00", vm.MonitorNextText);
        _now = _now.AddSeconds(5 * 60 - 48);
        Assert.Equal("Nästa uppdatering om 5:48", vm.MonitorNextText);
        _now = _now.AddSeconds(5 * 60 + 47.2);
        Assert.Equal("Nästa uppdatering om 0:01", vm.MonitorNextText);
        Loc.Use("en");
        Assert.Equal("Next update in 0:01", vm.MonitorNextText);
    }

    [Fact]
    public async Task TheCountdownSaysSoWhenNoTabWorks()
    {
        var vm = await SummaryAsync();
        foreach (var tab in vm.Tabs) tab.SetState(TabState.Running, null, activity: Activity.Idle);
        Assert.Equal("Ingen automatisk uppdatering – ingen flik arbetar", vm.MonitorNextText);
        Loc.Use("en");
        Assert.Equal("No automatic update – no tab is working", vm.MonitorNextText);
    }

    [Fact]
    public async Task APendingRunShowsUpdatingSoonWithTheTimeToTheEndOfTheGap()
    {
        var vm = await SummaryAsync();
        _now = _now.AddSeconds(30);
        vm.MonitorEvent();
        Assert.Equal("Uppdateras snart · om 1:30", vm.MonitorNextText);
        _now = _now.AddSeconds(90);
        Assert.Equal("Uppdateras snart", vm.MonitorNextText);
    }

    [Fact]
    public void TheCountdownTimerRunsOnlyWhileTheNoticeShows() => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var vm = new MainViewModel(new AppConfig { CheckForUpdates = false, Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Enabled = true }] });
        var window = new MainWindow(vm) { Width = 900, Height = 700 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var toast = window.FindControl<MonitorToastView>("MonitorToast")!;
            Assert.False(toast.IsVisible);
            Assert.False(toast.CountdownRunning);
            vm.ShowSampleMonitor();
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Assert.True(toast.IsVisible);
            Assert.True(toast.CountdownRunning);
            Assert.Equal(vm.MonitorNextText, toast.Next.Text);
            Assert.Equal(vm.MonitorRefreshTip, AutomationProperties.GetName(toast.Refresh));
            Assert.False(toast.Refresh.Focusable);
            vm.CloseMonitorSummary();
            Dispatcher.UIThread.RunJobs();
            Assert.False(toast.IsVisible);
            Assert.False(toast.CountdownRunning);
            vm.ToggleMonitorSummary();
            Dispatcher.UIThread.RunJobs();
            Assert.True(toast.CountdownRunning);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ALongStatusPansOnlyWithMotionAndUnfoldsOnHover(bool motion) => UiSession.Run(() =>
    {
        var before = MonitorToastView.Animate;
        MonitorToastView.Animate = motion;
        var vm = new MainViewModel(new AppConfig
        {
            CheckForUpdates = false, AssistantMonitor = true, Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Enabled = true }],
        });
        var window = new MainWindow(vm) { Width = 900, Height = 380 };
        try
        {
            window.Show();
            void Layout() { Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); }
            Layout();
            var toast = window.FindControl<MonitorToastView>("MonitorToast")!;
            var preview = toast.FindControl<TextBlock>("PreviewText")!;
            var page = window.FindControl<Grid>("MainPage")!;
            var original = page.Bounds;
            vm.ShowSampleMonitor(longText: true);
            Layout();
            Assert.True(preview.IsEffectivelyVisible);
            Assert.Equal(21, toast.Frame.Bounds.Height);
            Assert.Equal(vm.MonitorSummary, preview.Text);
            Assert.Equal(motion, toast.Panning);
            if (motion)
            {
                toast.AdvancePreview(3000);
                Assert.True(Assert.IsType<TranslateTransform>(preview.RenderTransform).X < 0);
            }
            else Assert.Equal(TextTrimming.CharacterEllipsis, preview.TextTrimming);
            window.MouseMove(toast.Frame.TranslatePoint(new Point(120, 10), window)!.Value);
            Layout();
            Assert.True(toast.Summary.IsEffectivelyVisible);
            Assert.False(preview.IsEffectivelyVisible);
            Assert.False(toast.Panning);
            Assert.Equal(original, page.Bounds);
            window.MouseMove(new Point(400, 300));
            Layout();
            Assert.True(preview.IsEffectivelyVisible);
            Assert.False(toast.Summary.IsEffectivelyVisible);
            Assert.Equal(motion, toast.Panning);
            vm.ShowSampleMonitor(compact: true);
            Layout();
            Assert.False(toast.Panning);
            vm.Tabs[0].SetMonitorFlag(new(1, MonitorFlagKind.Question, "Proceed?"));
            Layout();
            Assert.False(toast.Summary.IsEffectivelyVisible);
            Assert.True(preview.IsEffectivelyVisible);
            Assert.True(vm.HasMonitorFlagRows);
            vm.Tabs[0].SetMonitorFlag(null);
            Layout();
            Assert.False(toast.Summary.IsEffectivelyVisible);
            vm.CloseMonitorSummary();
            vm.ToggleMonitorSummary();
            Layout();
            Assert.True(toast.Summary.IsEffectivelyVisible);
            Assert.Equal(original, page.Bounds);
        }
        finally { window.Close(); MonitorToastView.Animate = before; }
    });

    [Fact]
    public void LongSummariesScrollBelowTheHeaderWithoutMovingTheMainPage() => UiSession.Run(() =>
    {
        var vm = new MainViewModel(new AppConfig
        {
            CheckForUpdates = false, AssistantMonitor = true,
            Tabs = Enumerable.Range(1, 12).Select(i => new TabConfig { Name = $"Atlas {i}", Directory = $"/srv/atlas{i}", Enabled = true }).ToList(),
        });
        var window = new MainWindow(vm) { Width = 900, Height = 380 };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var toast = window.FindControl<MonitorToastView>("MonitorToast")!;
            var page = window.FindControl<Grid>("MainPage")!;
            var scroll = toast.FindControl<ScrollViewer>("SummaryScroll")!;
            var original = page.Bounds.Height;
            vm.ShowSampleMonitor(longText: true);
            foreach (var tab in vm.Tabs) tab.SetMonitorFlag(new(1, MonitorFlagKind.Problem, new string('x', 300)));
            vm.ShowMonitorSummary = true; // Pinned even without a question.
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Assert.True(toast.IsEffectivelyVisible);
            Assert.True(scroll.Extent.Height > scroll.Viewport.Height, $"Extent {scroll.Extent}, viewport {scroll.Viewport}");
            Assert.Equal(original, page.Bounds.Height);
            Assert.True(toast.Frame.TranslatePoint(new Point(0, toast.Frame.Bounds.Height), window)!.Value.Y
                > page.TranslatePoint(default, window)!.Value.Y);
            var top = toast.Close.TranslatePoint(default, window);
            scroll.ScrollToEnd();
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Assert.True(scroll.Offset.Y > 0);
            Assert.Equal(top, toast.Close.TranslatePoint(default, window));
            vm.ShowSampleMonitor(longText: false);
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Assert.Equal(0, scroll.Offset.Y);
            vm.CloseMonitorSummary();
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Assert.Equal(original, page.Bounds.Height);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void AQuestionStaysCompactUntilOpenedAndNeverTakesTheKeyboard() => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var vm = new MainViewModel(new AppConfig
        {
            CheckForUpdates = false,
            Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Enabled = true }, new() { Name = "Boreal", Directory = "/srv/boreal", Enabled = true }],
        });
        var atlas = vm.Tabs[0];
        atlas.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab1");
        atlas.SetState(TabState.Running, null);
        var boreal = vm.Tabs[1];
        boreal.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab2");
        boreal.SetState(TabState.Running, null);
        var window = new MainWindow(vm) { Width = 900, Height = 700 };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            var toast = window.FindControl<MonitorToastView>("MonitorToast")!;
            var mainButton = window.FindControl<ToggleButton>("MainMonitorButton")!;
            // #678: the line is gone from every view.
            Assert.DoesNotContain(window.GetVisualDescendants().OfType<Control>(), c => c.Name == "MonitorLine");
            Assert.False(toast.IsVisible);
            Assert.False(mainButton.IsVisible);

            window.OpenTerminalView(atlas);
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            window.TerminalViewControl.FocusTerminal();
            Dispatcher.UIThread.RunJobs();
            var focused = window.FocusManager!.GetFocusedElement();
            Assert.NotNull(focused);
            var terminalHeight = window.TerminalViewControl.Bounds.Height;
            var terminalButton = window.TerminalViewControl.SummaryButton;
            Assert.False(terminalButton.IsVisible);

            vm.ShowSampleMonitor(longText: true);
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Assert.True(toast.IsEffectivelyVisible);
            Assert.True(terminalButton.IsEffectivelyVisible);
            Assert.False(terminalButton.IsChecked);
            Assert.True(terminalButton.Focusable);
            Assert.Equal(vm.MonitorSummaryButtonTip, AutomationProperties.GetName(terminalButton));
            Assert.True(vm.CompactTerminalSummary);
            // The scroll content is only attached to the visual tree on first expansion.
            var details = toast.FindControl<ScrollViewer>("SummaryScroll")!;
            Assert.False(details.IsVisible);
            Assert.Equal(21, toast.Frame.Bounds.Height);
            Assert.True(boreal.HasMonitorFlag);
            Assert.Same(focused, window.FocusManager.GetFocusedElement());
            // Hovering reveals the question only while the pointer stays on the summary.
            window.MouseMove(toast.Frame.TranslatePoint(new Point(120, 10), window)!.Value);
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Assert.True(toast.Summary.IsEffectivelyVisible);
            window.MouseMove(new Point(400, 500));
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Assert.True(vm.CompactTerminalSummary);
            // The button pins the summary without changing the terminal grid.
            terminalButton.IsChecked = true;
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Assert.True(vm.MonitorSummaryExpanded);
            Assert.Equal(vm.MonitorSummary, toast.Summary.Text);
            Assert.Equal(TextTrimming.None, toast.Summary.TextTrimming);
            Assert.Equal(0, toast.Summary.MaxLines);
            Assert.InRange(toast.Frame.Bounds.Width, 800, 960);
            Assert.True(toast.Summary.Bounds.Height > 2 * toast.Summary.FontSize);
            Assert.Equal(AutomationLiveSetting.Polite, AutomationProperties.GetLiveSetting(toast.Frame));
            Assert.Equal(vm.MonitorSummaryName, AutomationProperties.GetName(toast.Frame));
            var corner = toast.Frame.TranslatePoint(new Point(toast.Frame.Bounds.Width, toast.Frame.Bounds.Height), window)!.Value;
            var terminalTop = window.TerminalViewControl.TranslatePoint(default, window)!.Value.Y;
            Assert.True(corner.Y > terminalTop);
            Assert.Equal(terminalHeight, window.TerminalViewControl.Bounds.Height);
            Assert.Equal(window.Bounds.Width / 2, corner.X - toast.Frame.Bounds.Width / 2, 1);
            // Nothing in it takes the keyboard: showing it left the focus on the terminal. #679: only the flagged tabs' rows are tab
            // stops (for a keyboard already in the window), × never is.
            Assert.Same(focused, window.FocusManager.GetFocusedElement());
            var rows = toast.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("monitor-flag-row")).ToList();
            var row = Assert.Single(rows);
            // #732: the speaker button is a tab stop too, but shows only while read-aloud is on (off here).
            Assert.Equal(rows, toast.GetVisualDescendants().OfType<InputElement>().Where(e => e.Focusable && e.IsEffectivelyVisible));
            Assert.False(toast.Mute.IsEffectivelyVisible);
            Assert.True(row.IsTabStop);
            Assert.False(toast.Close.Focusable);
            Assert.Equal(Loc.Format("monitor.row.name", "Boreal", Loc.Get("monitor.row.question"), "Väntar på besked om vilken gren rättelsen ska till."),
                AutomationProperties.GetName(row));
            Assert.Equal(Loc.Get("monitor.toast.source"), AutomationProperties.GetHelpText(toast.Frame));
            // A new run's summary while it shows updates it in place: still no focus change.
            vm.ShowSampleMonitor(longText: false);
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Assert.Same(focused, window.FocusManager.GetFocusedElement());

            // The pointer over it holds it; × with the mouse closes it, and the terminal still has the keyboard.
            var close = toast.Close;
            var at = close.TranslatePoint(new Point(close.Bounds.Width / 2, close.Bounds.Height / 2), window)!.Value;
            window.MouseMove(at);
            Dispatcher.UIThread.RunJobs();
            vm.Clock = () => DateTimeOffset.Now.AddHours(1);
            vm.MonitorToastTick();
            Assert.True(vm.ShowMonitorSummary);
            window.MouseDown(at, MouseButton.Left);
            window.MouseUp(at, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.False(vm.ShowMonitorSummary);
            Assert.True(toast.IsVisible);
            Assert.True(vm.CompactTerminalSummary);
            Assert.False(toast.Summary.IsEffectivelyVisible);
            Assert.True(vm.AssistantMonitorLine);
            Assert.Same(focused, window.FocusManager.GetFocusedElement());
            Assert.False(terminalButton.IsChecked);
            window.UpdateLayout();
            Assert.Equal(terminalHeight, window.TerminalViewControl.Bounds.Height);

            // The button shows it again, pinned, and hides it; the main page has the same button.
            vm.ToggleMonitorSummary();
            Dispatcher.UIThread.RunJobs();
            Assert.True(toast.IsVisible);
            Assert.True(terminalButton.IsChecked);
            Assert.Same(focused, window.FocusManager.GetFocusedElement());
            window.CloseTerminalView();
            Dispatcher.UIThread.RunJobs();
            Assert.True(mainButton.IsEffectivelyVisible);
            Assert.True(mainButton.IsChecked);
            Assert.True(toast.IsEffectivelyVisible);
            mainButton.IsChecked = false;
            Assert.False(vm.ShowMonitorSummary);
            Assert.False(toast.IsVisible);
            // The marker stays.
            Assert.True(vm.Tabs[1].HasMonitorFlag);

            // #679: Enter on a flagged tab's row (the keyboard already in the window) goes to that tab the way its badge does
            // (MainWindow.GoToApproval: its terminal where it can be shown, else its status popup).
            TabViewModel? chosen = null, shown = null;
            toast.TabChosen += t => chosen = t;
            window.TerminalShown += t => shown = t;
            window.OpenTerminalView(atlas);
            vm.ToggleMonitorSummary();
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            row = toast.GetVisualDescendants().OfType<Button>().Single(b => b.Classes.Contains("monitor-flag-row"));
            row.Focus(NavigationMethod.Tab);
            window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            Assert.Same(boreal, chosen);
            if (boreal.CanShowTerminal) Assert.Same(boreal, shown);
            // Its pane header has the same AI badge with the same name.
            window.OpenTerminalView(boreal);
            Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
            var badge = window.TerminalViewControl.PaneViews[0].MonitorBadgeButton;
            Assert.True(badge.IsEffectivelyVisible);
            Assert.Equal(boreal.MonitorFlagName, AutomationProperties.GetName(badge));
            Assert.Equal(boreal.MonitorFlagPaneTip, ToolTip.GetTip(badge));
            // The badge shows the AI summary with its flagged tabs.
            vm.CloseMonitorSummary();
            badge.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.True(vm.MonitorSummaryPinned);
        }
        finally { window.Close(); }
    });
}
