using System.Text.Json.Nodes;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media.Imaging;
using Avalonia.VisualTree;
using Avalonia.Threading;

namespace BoosterAI;

/// <summary>
/// <c>--screenshot file.png [--window main|local-model|local-models|close|settings|install|import|restart|agent-starting|remove-project|close-tab|exit|alias|wsl-shutdown|wsl-restart|maintenance-restart|limit-reset|switch|handoff|resume|switch-unknown|auto-switch|memory-reclaim|agent-yolo|wsl|unsaved|setup|releases|voice|issues|messages|contact|uninstall] [--theme light|dark] [--config file.json] [--fake-wsl-update offer|updating|failed|done] [--fake-system-update-window confirm|run] [--fake-update [manual:]0.3.0] [--fake-update-phase downloading|unknown-size|stalled|installing|restarting|failed|network|done|not-applied] [--fake-status [error:]text] [--fake-denied] [--fake-changed] [--fake-restartable N] [--fake-peek [N]] [--fake-peek-usage] [--fake-peek-pinned] [--fake-show-unknown] [--fake-setup [cli|wsl|alias]] [--fake-long-status] [--check-clipping] [--fake-agent-list [N]] [--fake-command-list [N]] [--fake-open-list N] [--fake-new-subtab] [--fake-row-menu [N]] [--fake-rename [N]] [--fake-memory-reclaim gradual|dropcache|disabled|other|old|unknown] [--fake-limits] [--fake-old-limits] [--read-limits] [--fake-limit-change [seconds]] [--fake-quota] [--fake-dots] [--fake-resources] [--fake-boost [active]] [--fake-channel status|question|answered|cancelled|stale-status|new-status|receipt] [--fake-monitor [long|compact]] [--fake-monitor-hover [muted|focus]] [--fake-system-voices none|en|sv,en] [--fake-voice-os windows|mac|linux] [--fake-speech-notice system|embedded] [--fake-speech-preview playing|missing] [--fake-voice-models] [--fake-speech-download] [--fake-speech-incomplete] [--fake-save-notice] [--fake-credits [reset]] [--fake-balance] [--fake-approval] [--fake-focus] [--fake-restarting] [--fake-wsl-down] [--fake-usage-history] [--fake-usage-today] [--fake-usage-view [N]] [--fake-resource-history [linux|wsl|unknown]] [--fake-account-statistics [claude|codex|agy|empty|quota]] [--fake-period-today] [--fake-token-bars] [--fake-chart-hover F] [--fake-terminal-switch] [--fake-zoom] [--fake-paste-notice] [--fake-agent-menu] [--fake-context waiting|question|confirm] [--fake-terminal-layout id] [--fake-auto-layout id] [--fake-layout-menu] [--fake-more-menu [N]] [--fake-detached [id]] [--fake-incoming-drop N[:empty]] [--fake-pane-drag S:T] [--fake-turned-off [N]] [--fake-pane-usage [N|quota]] [--fake-shortcuts] [--fake-ctrl-links] [--fake-fullscreen] [--fake-titlebar] [--fake-thumbnail [N]] [--fake-thumbnail-state starting|empty|nomirror] [--anim-time ms]</c>:
/// renders a window with Avalonia's headless Skia platform. Nothing is shown on the desktop and no
/// focus changes. The window frame (title bar) is not drawn; only the client area.
/// </summary>
internal sealed record ScreenshotOptions(string File, string Window, string? FakeUpdate, string? FakeStatus, bool FakeDenied, bool FakeChanged,
    int? FakePeek = null, bool FakePeekPinned = false, int FakeRestartable = 0, string? FakeSetup = null, string? Tab = null, bool FakeOptimization = false, int? FakeMemoryCap = null,
    string? Section = null, string? FakeMemoryState = null, int? Width = null, int? Height = null, bool FakeOrchestraIdle = false, int? FakeMemorySaved = null,
    bool FakeLongStatus = false, bool CheckClipping = false, string? FakeMemoryReclaim = null, int? FakeAgentList = null, int? FakeCommandList = null,
    bool FakeNewSubTab = false, int? FakeRowMenu = null, bool FakeLimits = false, bool FakeQuota = false, bool FakeDots = false, bool FakeLimitChange = false,
    string? FakeChannel = null, int? FakeRename = null, bool FakeSaveNotice = false, string? FakeCredits = null, bool FakeBalance = false, bool FakeApproval = false, bool FakeFocus = false, bool FakeRestarting = false, int? FakeBoxHover = null, int? FakeBoxFocus = null, bool FakeResources = false, bool FakeShowUnknown = false, bool FakeUsageHistory = false, int? FakeUsageView = null, double? FakeChartHover = null, bool FakeFullScreen = false, bool FakeTitleBar = false, string? FakeAccountStatistics = null, string? FakeResourceHistory = null);

internal static class Screenshot
{
    public static bool Active { get; private set; }

    /// <summary>
    /// --anim-time ms (#308): the moment of the working dot's turning arc to render, in milliseconds after it started, so a series of
    /// screenshots shows it move. Without it a screenshot is still: no animation runs.
    /// </summary>
    public static double? AnimTime { get; private set; }

    /// <summary>With --anim-time, the animations run only from this point, so the screenshot knows when they started.</summary>
    public static bool AnimRunning { get; private set; }

    public static ScreenshotOptions? Parse(string[] args)
    {
        var file = Value(args, "--screenshot");
        if (file is null) return null;
        if (Value(args, "--config") is { } cfg) ConfigStore.UseFile(cfg);
        Active = true;
        AnimTime = double.TryParse(Value(args, "--anim-time"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var ms) && ms >= 0 ? ms : null;
        return new ScreenshotOptions(file, Value(args, "--window") ?? "main", Value(args, "--fake-update"), Value(args, "--fake-status"), args.Contains("--fake-denied"),
            args.Contains("--fake-changed") || Value(args, "--window") == "restart", FakePeekIndex(args), args.Contains("--fake-peek-pinned"),
            int.TryParse(Value(args, "--fake-restartable"), out var r) ? r : 0,
            args.Contains("--fake-setup") ? (Value(args, "--fake-setup") is "wsl" or "alias" ? Value(args, "--fake-setup") : "cli") : null,
            Value(args, "--tab"), args.Contains("--fake-optimization"),
            int.TryParse(Value(args, "--fake-memory-cap"), out var cap) ? cap : null,
            Value(args, "--section"), Value(args, "--fake-memory-state"),
            int.TryParse(Value(args, "--width"), out var width) ? width : null,
            int.TryParse(Value(args, "--height"), out var height) ? height : null, args.Contains("--fake-orchestra-idle"),
            int.TryParse(Value(args, "--fake-memory-saved"), out var saved) ? saved : null,
            args.Contains("--fake-long-status"), args.Contains("--check-clipping"), Value(args, "--fake-memory-reclaim"),
            !args.Contains("--fake-agent-list") ? null : int.TryParse(Value(args, "--fake-agent-list"), out var list) ? list : 0,
            !args.Contains("--fake-command-list") ? null : int.TryParse(Value(args, "--fake-command-list"), out var commandRow) ? commandRow : 0,
            args.Contains("--fake-new-subtab"),
            !args.Contains("--fake-row-menu") ? null : int.TryParse(Value(args, "--fake-row-menu"), out var menu) ? menu : -1,
            args.Contains("--fake-limits"), args.Contains("--fake-quota"), args.Contains("--fake-dots"), args.Contains("--fake-limit-change"),
            !args.Contains("--fake-channel") ? args.Contains("--fake-save-notice") ? "status" : null
                : Value(args, "--fake-channel") is "question" or "answered" or "cancelled" or "stale-status" or "new-status" or "receipt" ? Value(args, "--fake-channel") : "status",
            !args.Contains("--fake-rename") ? null : int.TryParse(Value(args, "--fake-rename"), out var rename) ? rename : 0,
            args.Contains("--fake-save-notice"),
            !args.Contains("--fake-credits") ? null : Value(args, "--fake-credits") == "reset" ? "reset" : "",
            args.Contains("--fake-balance"),
            args.Contains("--fake-approval"),
            args.Contains("--fake-focus"), args.Contains("--fake-restarting"),
            !args.Contains("--fake-box-hover") ? null : int.TryParse(Value(args, "--fake-box-hover"), out var boxHover) ? boxHover : 0,
            !args.Contains("--fake-box-focus") ? null : int.TryParse(Value(args, "--fake-box-focus"), out var boxFocus) ? boxFocus : 0,
            args.Contains("--fake-resources"), args.Contains("--fake-show-unknown"), args.Contains("--fake-usage-history") || args.Contains("--fake-usage-view"),
            !args.Contains("--fake-usage-view") ? null : int.TryParse(Value(args, "--fake-usage-view"), out var usageView) ? usageView : 0,
            !args.Contains("--fake-chart-hover") ? null : double.TryParse(Value(args, "--fake-chart-hover"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var chartHover) ? chartHover : 0.5,
            args.Contains("--fake-fullscreen"), args.Contains("--fake-titlebar"),
            args.Contains("--fake-account-statistics") ? Value(args, "--fake-account-statistics") ?? "codex" : null,
            args.Contains("--fake-resource-history") ? Value(args, "--fake-resource-history") ?? "linux" : null);
    }

    /// <summary>Populates the resource detail and performance preview with invented readings.</summary>
    private static void ShowSampleResourceHistory(TabViewModel tab, string gpuMode)
    {
        var now = DateTime.UtcNow;
        const long gib = 1L << 30;
        // #659: sparser earlier readings back to three hours, with a pause between runs, for the longer ranges.
        for (var i = 0; i < 520; i++)
        {
            if (i is >= 190 and <= 250) continue;
            var at = now.AddSeconds(-20 * (540 - i));
            var cpu = 0.12 + 1.6 * Math.Pow(Math.Sin(i / 40.0), 4) + 0.3 * Math.Sin(i * 0.9);
            var memory = (long)((1.4 + 0.9 * Math.Sin(i / 90.0) * Math.Sin(i / 90.0)) * gib);
            var gpu = gpuMode == "unknown" || i < 60 ? null : new GpuReading(Math.Max(0, 0.4 * Math.Sin(i / 33.0)), gpuMode == "wsl");
            tab.ApplyResourcePoll(new(Math.Max(0.02, cpu), "compiler", cpu * 0.3, memory, gpu), gpu is { WholeWsl: true } ? gpu : null, at, at);
        }
        for (var i = 0; i <= 146; i++)
        {
            // Invented build bursts, rising RSS and a break between runs.
            if (i is >= 51 and <= 65) continue;
            var at = now.AddSeconds(-2 * (146 - i));
            var cpu = 0.17 + (0.15 + 0.85 * Math.Pow(Math.Sin(i / 13.0), 6)) * (2.1 + 1.2 * Math.Sin(i * 0.77));
            var memory = (long)((2 + (i / 35) * 0.7 + 0.24 * Math.Sin(i / 7.0)) * gib);
            var gpu = gpuMode == "unknown" || i is < 24 or (>= 102 and <= 114)
                ? null : new GpuReading(Math.Max(0, 0.6 * Math.Sin(i / 10.0) + 0.13 * Math.Sin(i * 1.7)), gpuMode == "wsl");
            tab.ApplyResourcePoll(new(cpu, "compiler", cpu * 0.3, memory, gpu), gpu is { WholeWsl: true } ? gpu : null, at, at);
        }
    }

    private static void ShowSampleTabIssues(MainViewModel vm)
    {
        var (sv, at) = (Loc.Language == "sv", vm.Clock());
        RepositoryIssue Issue(int number, string swedish, string english, int done = 0, int tasks = 0) =>
            new(number, sv ? swedish : english, ["in-progress"], [], at, 0, TasksDone: done, Tasks: tasks);
        RepositoryIssue[] issues =
        [
            Issue(214, "Inloggningen glömmer vald organisation efter omladdning", "Sign-in forgets the chosen organization after a reload"),
            Issue(209, "Visa senaste synkning i sidhuvudet", "Show the latest sync in the header", 2, 5),
            Issue(201, "Snabbare sökning i stora projekt", "Faster search in large projects"),
        ];
        foreach (var (tab, numbers) in vm.Tabs.Where(t => t.IsAlive).Zip(new int[][] { [214, 209, 201], [209] }))
        {
            tab.SetSampleIssues("example/atlas", issues);
            tab.SetChannel(tab.Channel with { Status = new AgentStatus(AgentState.Working, sv ? "Kör testerna" : "Running the tests", at.ToUnixTimeMilliseconds(), numbers.Length)
                { Issues = new(numbers, [new(214, 65)]) } });
        }
    }

    private static void ShowSampleAccountStatistics(MainViewModel vm, MainWindow window, string which)
    {
        var agent = which is "agy" or "claude" ? which : "codex";
        vm.RefreshModelGauges();
        var card = vm.ModelGaugeItems.First(c => c.Agent == agent);
        var model = window.OpenAccountStatistics(card, sample: true);
        var now = vm.LimitsClock();
        IReadOnlyList<TokenReading> readings = [];
        if (which is not ("empty" or "agy"))
        {
            string[] names = agent == "codex" ? ["gpt-5.4", "gpt-5.3-codex", "gpt-5.4-mini"] : ["claude-sonnet-4-6", "claude-opus-4-6", "claude-haiku-4-5"];
            var sizes = new[] { 105_800, 38_500, 177_000, 104_400, 0, 183_900, 89_300 };
            var tabCount = vm.Tabs.Count(tab => tab.Llm == agent && tab.QuotaAccountKey == card.Key);
            readings = sizes.SelectMany((size, day) => size == 0 ? [] : new TokenReading[]
            {
                new(now.AddDays(-day).AddHours(-1), names[0], tabCount > 0 ? 0 : null, size * 4, size / 3),
                new(now.AddDays(-day).AddHours(-2), names[1], tabCount > 1 ? 1 : null, size * 2, size / 4),
                new(now.AddDays(-day).AddHours(-3), names[2], null, size, size / 5),
            }).ToArray();
        }
        model.SetReport(new(which == "agy" ? TokenReportState.Unsupported : TokenReportState.Available, readings), now);
        // --fake-period-today (#563): the period Today (since local midnight) selected for the chart and the breakdowns.
        if (Environment.GetCommandLineArgs().Contains("--fake-period-today")) model.SelectedPeriod = model.Periods.First(p => p.IsToday);
        if (Environment.GetCommandLineArgs().Contains("--fake-token-bars"))
            window.AccountStatisticsPage.FindControl<RadioButton>("TokenBarsMode")!.IsChecked = true;
    }

    private static int? FakePeekIndex(string[] args) =>
        !args.Contains("--fake-peek") && !args.Contains("--fake-peek-pinned") ? null : int.TryParse(Value(args, args.Contains("--fake-peek") ? "--fake-peek" : "--fake-peek-pinned"), out var n) ? n : 0;

    private static string? Value(string[] args, string name)
    {
        var i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    private static ImportViewModel SampleImport()
    {
        var vm = new ImportViewModel([]);
        vm.ShowSample(OperatingSystem.IsWindows() ? @"C:\Users\me\Documents" : "/home/me/Documents");
        return vm;
    }

    private static AgentInfo SampleYolo()
    {
        var agent = new AgentInfo(new("codex", "file", "/sample/bin/codex")
        { Help = "--dangerously-bypass-approvals-and-sandbox" });
        agent.SelectedMode = agent.ModeChoices.Single(c => c.Mode == AgentMode.Yolo);
        return agent;
    }

    /// <summary>
    /// --window setup [--section welcome|settings|projects|install|progress|done|upgrade]: the setup wizard with a
    /// neutral sample plan (C:\Users\me\...) and, for projects and later, a fixed project list; no disk scan, nothing installed.
    /// </summary>
    private static InstallWizardWindow SampleWizard(App app, string? section)
    {
        var window = app.CreateWizard(Installer.SamplePlan(), installed: section == "upgrade");
        var vm = (InstallWizardViewModel)((Control)window.Content!).DataContext!;
        vm.SearchRootDefault = @"C:\Users\me\Documents";
        // Synthetic agent status: no shell check runs for a screenshot.
        vm.ApplyDetection(new SetupStatus(WslState.Ok, ["Ubuntu"],
            [new("claude", "file", "/sample/bin/claude"), new("codex", "none", null), new("agy", "file", "/sample/bin/agy"),
             new("aider", "none", null), new("interpreter", "none", null), new("openhands", "none", null)], true, false));
        var step = section switch
        {
            null or "welcome" or "upgrade" => InstallWizardViewModel.Step.Welcome,
            "settings" => InstallWizardViewModel.Step.Settings,
            "projects" => InstallWizardViewModel.Step.Projects,
            "install" or "progress" => InstallWizardViewModel.Step.Install,
            "done" => InstallWizardViewModel.Step.Done,
            _ => throw new ArgumentException($"Unknown --section '{section}' for --window setup (welcome, settings, projects, install, progress, done or upgrade)"),
        };
        if (step >= InstallWizardViewModel.Step.Projects) vm.ShowSampleProjects(@"C:\Users\me\Documents");
        if (section == "progress") vm.ShowSampleProgress();
        vm.Current = step;
        return window;
    }

    private static LocalModelWindow SampleLocalModel(string? state)
    {
        var vm = new LocalModelViewModel("aider", "ollama/example-coder:7b-q4");
        if (state is not null) vm.ShowSample(state);
        return new LocalModelWindow(vm);
    }

    private static LocalModelsWindow SampleLocalModels(string? state)
    {
        var vm = new LocalModelsViewModel();
        vm.ShowSample(state);
        return new LocalModelsWindow(vm);
    }

    /// <summary>
    /// --fake-memory-reclaim gradual|dropcache|disabled|other|old|unknown: a neutral autoMemoryReclaim state (#183) on the
    /// optimization pages; old and unknown leave the key unset on WSL 1.2.5 or an unreadable version. Default: unset, WSL 2.6.3.
    /// </summary>
    private static void SampleReclaim(MainViewModel vm, string? state)
    {
        var supported = new Version(2, 6, 3);
        var (setting, version) = state switch
        {
            null => (new MemoryReclaimSetting(MemoryReclaimMode.NotSet, null), supported),
            "gradual" => (new(MemoryReclaimMode.Gradual, "gradual"), supported),
            "dropcache" => (new(MemoryReclaimMode.DropCache, "dropCache"), supported),
            "disabled" => (new(MemoryReclaimMode.Disabled, "disabled"), supported),
            "other" => (new(MemoryReclaimMode.Other, "sometimes"), supported),
            "old" => (new(MemoryReclaimMode.NotSet, null), new Version(1, 2, 5)),
            "unknown" => (new(MemoryReclaimMode.NotSet, null), (Version?)null),
            _ => throw new ArgumentException("Unknown --fake-memory-reclaim: " + state),
        };
        vm.Optimization.Reclaim.ShowFake(setting, version);
    }

    /// <summary>--window memory-reclaim: the confirmation for writing gradual (or removing it with --fake-memory-reclaim gradual).</summary>
    private static IReadOnlyList<UnsavedItem> SampleUnsaved(MainViewModel vm) =>
        [new(Loc.Format("unsaved.compact", "claude", "sample-model"), true, () => { }, () => { }),
         new(Loc.Format("unsaved.wsl", 12), true, () => { }, () => { })];

    private static ConfirmSetupWindow SampleMemoryReclaim(MainViewModel vm, string? state)
    {
        vm.Optimization.ShowFakeUnoptimized(savedGb: 24);
        SampleReclaim(vm, state);
        var value = vm.Optimization.Reclaim.Mode == MemoryReclaimMode.Gradual ? null : WslMemoryReclaim.Gradual;
        return ConfirmSetupWindow.MemoryReclaim(value, vm.Optimization.Reclaim.Preview(value), @"C:\Users\me\.wslconfig");
    }

    /// <summary>
    /// --window releases [--section FROM..TO|VERSION|all]: What's new (#252) for that range from the built-in release data,
    /// with the screenshots read from the repository's docs/ folder; no network. FROM..TO (either side may be empty) as the
    /// update bar passes it, VERSION alone as the range from the release before it; default all releases. latest or latest:FROM..TO shows only the newest release of the range, as the version link does (#266).
    /// </summary>
    /// <summary>A tab's issue list (#769) with invented issues and no network; <c>--section token</c> shows it without a saved token.</summary>
    private static IssueListWindow SampleIssues(string? section)
    {
        var now = DateTimeOffset.UtcNow;
        var github = new GitHubIssues(new HttpClient(new SampleIssuesApi(now)), () => section == "token" ? null : "sample");
        var vm = new IssueListViewModel(github, "Atlas", () => "example/atlas", () => [214, 209], () => now);
        // Off this thread, which no loop serves yet.
        Task.Run(async () =>
        {
            await vm.LoadAsync();
            if (vm.Groups.FirstOrDefault()?.Rows[0] is not { } first) return;
            first.IsExpanded = true;
            await first.CommentsTask;
        }).GetAwaiter().GetResult();
        return new IssueListWindow(vm);
    }

    private sealed class SampleIssuesApi(DateTimeOffset now) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            // JSON nodes, not a serialized object: the release is trimmed (#470).
            JsonObject Issue(int number, string title, int hours, int comments, params string[] labels) => new()
            {
                ["number"] = number, ["title"] = title, ["state"] = "open", ["comments"] = comments, ["updated_at"] = now.AddHours(-hours).ToString("o"),
                ["labels"] = new JsonArray([.. labels.Select(name => new JsonObject { ["name"] = name })]),
            };
            JsonObject Comment(string login, DateTimeOffset at, string text) => new()
            {
                ["user"] = new JsonObject { ["login"] = login }, ["created_at"] = at.ToString("o"), ["body"] = text,
            };
            var sv = Loc.Language == "sv";
            JsonNode[] body = request.RequestUri!.AbsolutePath.EndsWith("/comments", StringComparison.Ordinal)
                ?
                [
                    Comment("example-reviewer", now.AddHours(-5), sv ? "Gäller även när sidan laddas om i en annan webbläsarflik." : "Also happens when the page is reloaded in another browser tab."),
                    Comment("example-dev", now.AddMinutes(-25), sv ? "Felet är återskapat i ett test.\nRättningen körs mot hela testsviten nu." : "The fault is reproduced in a test.\nThe fix runs against the whole test suite now."),
                ]
                :
                [
                    Issue(214, sv ? "Inloggningen glömmer vald organisation efter omladdning" : "Sign-in forgets the chosen organization after a reload", 1, 2, "bug", "priority: high", "in-progress"),
                    Issue(209, sv ? "Visa senaste synkning i sidhuvudet" : "Show the latest sync in the header", 3, 1, "enhancement", "in-progress"),
                    Issue(201, sv ? "Snabbare sökning i stora projekt" : "Faster search in large projects", 20, 4, "performance", "integration-ready"),
                    Issue(198, sv ? "Exportera rapporten som CSV" : "Export the report as CSV", 30, 0, "enhancement", "priority: medium"),
                    Issue(187, sv ? "Tydligare felmeddelande när filen är för stor" : "Clearer message when the file is too large", 90, 3, "bug", "priority: low"),
                ];
            return Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.OK) { Content = new StringContent(new JsonArray(body).ToJsonString()) });
        }
    }

    private static ReleaseNotesWindow SampleReleaseNotes(string? section)
    {
        var range = ReleaseRange.All;
        var latest = section is not null && section.StartsWith("latest", StringComparison.Ordinal);
        if (latest) section = section!.Length > 7 && section[6] == ':' ? section[7..] : null;
        if (section is { Length: > 0 } and not "all")
        {
            var parts = section.Split("..");
            range = parts.Length == 2 ? new ReleaseRange(AppVersion.Parse(parts[0]), AppVersion.Parse(parts[1]))
                : AppVersion.Parse(section) is { } only ? new ReleaseRange(only, only)
                : throw new ArgumentException($"Unknown --section '{section}' for --window releases (FROM..TO, VERSION or all)");
        }
        var vm = new ReleaseNotesViewModel(OfflineReleaseNotesSource.ForScreenshot(), range, latestOnly: latest);
        vm.LoadImagesAsync().GetAwaiter().GetResult();
        return new ReleaseNotesWindow(vm);
    }

    /// <summary>
    /// The voice popup (#568, #572, #573, #590) with a neutral sample text, one voice-area state per section (<see cref="VoicePromptViewModel.SampleSections"/>):
    /// <c>review</c> (default: AI-refined, with the send countdown), <c>ready</c> (empty box), <c>text</c> (edited text), <c>done</c> (a fresh
    /// transcript with the check), <c>listening</c> (0:12), <c>ending</c> (the last 15 s), <c>correction</c> (a spoken correction being recorded),
    /// <c>transcribing</c>, <c>rewriting</c>, <c>applying</c> (a correction being applied), <c>question</c> with a fake clarifying question and a
    /// typed answer, or <c>error</c> (a failed AI correction). The recipients are the config's first three AI tabs
    /// with invented validity (a subtab as "Parent › Name"); no microphone, model, agent or tab is used, and Send does nothing.
    /// </summary>
    private static VoicePromptWindow SampleVoice(MainViewModel vm, string? section)
    {
        if (section is not null && !VoicePromptViewModel.SampleSections.Contains(section))
            throw new ArgumentException($"Unknown --section '{section}' for --window voice ({string.Join(", ", VoicePromptViewModel.SampleSections)})");
        var recipients = vm.Tabs.Where(t => t.Llm.Length > 0 && t.Llm != Catalog.ShellOnly).Take(3).Select(t => new VoiceRecipient(
            $"{vm.Tabs.IndexOf(t) + 1}. {(t.Parent is { } parent ? $"{parent.Name} › {t.Name}" : t.Name)}", () => true,
            (_, _) => Task.FromResult(false), t.Llm, t.Model, (t.Parent ?? t).Color)).ToList();
        if (recipients.Count == 0) recipients.Add(new VoiceRecipient("Atlas", () => true, (_, _) => Task.FromResult(false), "claude", "", ""));
        var options = new VoicePromptOptions("", "Ubuntu", true, true, recipients[0].Agent, "standard", "", AutoSubmitSeconds: 4) with { AllowQuestions = true, PushToTalkKey = vm.VoicePushToTalkKey };
        var model = new VoicePromptViewModel(null, null, options, recipients, recipients[0]);
        model.ShowSample(section ?? "review");
        return new VoicePromptWindow(model) { Sample = true };
    }

    /// <summary>The valid <c>--window</c> values and how to build each window. The error message, and the docs checked by a test, use these names.</summary>
    internal static readonly IReadOnlyDictionary<string, Func<ScreenshotOptions, MainViewModel, App, Window>> Windows =
        new Dictionary<string, Func<ScreenshotOptions, MainViewModel, App, Window>>
        {
            ["main"] = (o, vm, app) => new MainWindow(vm),
            ["local-model"] = (o, vm, app) => SampleLocalModel(o.Section),
            ["local-models"] = (o, vm, app) => SampleLocalModels(o.Section),
            ["close"] = (o, vm, app) => new CloseAllWindow(vm.PrepareCloseAll(sample: true, confirm: o.Section == "confirm")),
            ["settings"] = (o, vm, app) => new SettingsWindow(vm),
            ["install"] = (o, vm, app) => new ConfirmInstallWindow(vm.Tabs.First()),
            ["import"] = (o, vm, app) => new ImportProjectsWindow(SampleImport()),
            ["restart"] = (o, vm, app) => new ConfirmRestartWindow(vm.Tabs.First(t => t.IsChanged)),
            // --window agent-starting (#614): the Agent and Model picker's restart question for a tab that still starts.
            ["agent-starting"] = (o, vm, app) =>
            {
                var tab = vm.Tabs.First(t => t.IsAi); tab.SetState(TabState.Starting, null);
                var next = tab.ToConfig(forLaunch: true); next.Model = "sonnet";
                return new ConfirmRestartWindow(tab, next, askContext: false);
            },
            ["remove-project"] = (o, vm, app) => new ConfirmRemoveProjectWindow(new(vm.Projects.First().Name, vm.Tabs.Count(t => t.Parent == vm.Projects.First()))),
            ["close-tab"] = (o, vm, app) => new ConfirmCloseTabWindow(CloseTabQuestion.For(vm.Tabs.First(t => t.IsActiveForClose), vm.Tabs)),
            ["exit"] = (o, vm, app) => new ConfirmChoiceWindow(ChoiceQuestion.Exit(vm.ExitMinimizesToTray)),
            ["alias"] = (o, vm, app) => ConfirmSetupWindow.Aliases(["claude", "codex"]),
            ["wsl-shutdown"] = (o, vm, app) => ConfirmSetupWindow.ShutdownWsl(),
            ["wsl-restart"] = (o, vm, app) => ConfirmSetupWindow.ShutdownWsl(rescue: true),
            ["maintenance-restart"] = (o, vm, app) => ConfirmSetupWindow.MaintenanceRestart("Atlas\nAtlas · Review\nHarbor"),
            ["limit-reset"] = (o, vm, app) => ConfirmSetupWindow.UseReset("Work", 2),
            ["switch"] = (o, vm, app) => new ConfirmChoiceWindow(ChoiceQuestion.Switch(vm.SampleSwitchOffer(), vm.AsksSwitchHandoff)),
            ["handoff"] = (o, vm, app) => new ConfirmChoiceWindow(ChoiceQuestion.SendContext(vm.SampleHandoffTab())),
            ["resume"] = (o, vm, app) => new ConfirmChoiceWindow(vm.SampleResumeQuestion()),
            ["switch-unknown"] = (o, vm, app) => new ConfirmChoiceWindow(ChoiceQuestion.SwitchUnknown(vm.SampleSwitchOffer())),
            ["auto-switch"] = (o, vm, app) => new ConfirmChoiceWindow(ChoiceQuestion.EnableAutoSwitch()),
            ["memory-reclaim"] = (o, vm, app) => SampleMemoryReclaim(vm, o.FakeMemoryReclaim),
            ["agent-yolo"] = (o, vm, app) => ConfirmSetupWindow.AgentMode(SampleYolo()),
            ["wsl"] = (o, vm, app) => ConfirmSetupWindow.Wsl(),
            ["unsaved"] = (o, vm, app) => new UnsavedChangesWindow(SampleUnsaved(vm)),
            ["setup"] = (o, vm, app) => SampleWizard(app, o.Section),
            ["releases"] = (o, vm, app) => SampleReleaseNotes(o.Section),
            ["voice"] = (o, vm, app) => SampleVoice(vm, o.Section),
            ["issues"] = (o, vm, app) => SampleIssues(o.Section),
            // --window messages (#791): what the agents in a project's tabs have written to each other.
            ["messages"] = (o, vm, app) => { vm.ShowSampleTabMessages(); return new TabMessagesWindow(new(vm, vm.Projects.First())); },
            ["contact"] = (o, vm, app) => new ConfirmChoiceWindow(MainViewModel.ContactQuestion("Server", Loc.Language == "sv" ? "Klient" : "Client")),
            ["uninstall"] = (o, vm, app) => ConfirmSetupWindow.Uninstall(Installer.SamplePlan()),
        };

    /// <summary>The valid <c>--window</c> values as written in the error message and docs: "a, b or c".</summary>
    internal static string WindowNames
    {
        get
        {
            var names = Windows.Keys.ToArray();
            return string.Join(", ", names[..^1]) + " or " + names[^1];
        }
    }

    public static int Run(ScreenshotOptions o)
    {
        AppBuilder.Configure<App>()
            .UseSkia()
            .UseHeadless(new AvaloniaHeadlessPlatformOptions { UseHeadlessDrawing = false })
            .SetupWithoutStarting();
        var app = (App)Application.Current!;
        // Sample tab statuses, as before (the real window shows the real ones).
        TerminalHider.Supported = true; // the setting "Show the WSL window" is Windows-only (#393)
        TerminalFocus.Supported = true; // the headless run is on Linux, the real window on Windows shows the action (#213)
        var vm = new MainViewModel(app.Config);
        // Every window follows the config's window zoom (#304).
        WindowZoomState.App = vm.WindowZoom;
        vm.ShowSampleStatus();
        // --fake-limits: invented plan limits (#199, #200) in the main window's Agent boxes and on the Accounts page; no file is read.
        if (o.FakeAccountStatistics is not null)
        {
            var sampleNow = new DateTimeOffset(2026, 12, 10, 14, 0, 0, TimeSpan.Zero);
            vm.LimitsClock = () => sampleNow;
            vm.ShowSampleLimitsForAll();
            vm.ShowSampleAgents(codexConfigMismatch: o.Section == "codex-config");
            // With --fake-old-limits (#785): codex's page says that its login has expired.
            if (Environment.GetCommandLineArgs().Contains("--fake-old-limits")) vm.ShowSampleOldLimits();
            if (o.FakeAccountStatistics == "quota") vm.ShowSampleUsageHistory();
        }
        // --fake-old-limits (#782): the start page's model gauges with levels that are not current.
        else if (Environment.GetCommandLineArgs().Contains("--fake-old-limits")) vm.ShowSampleOldLimits();
        else if (o.FakeLimits) vm.ShowSampleLimitsForAll();
        // --read-limits (#469): the real limit readers in this environment (point HOME at a folder with invented data and unset CODEX_HOME/CLAUDE_CONFIG_DIR),
        // as the app's start does; the app-server read, history and notifications stay off and nothing is written.
        else if (Environment.GetCommandLineArgs().Contains("--read-limits"))
        {
            vm.AccountLimitsEnabled = true;
            vm.QuotaNotify = (_, _) => { };
            vm.RefreshAccountLimitsAsync(force: true).Wait(TimeSpan.FromSeconds(30));
            Dispatcher.UIThread.RunJobs();
            vm.RefreshModelGauges();
        }
        // --fake-agent-list: the roster's login lines (#326) show the Accounts page's invented statuses (logged in, logged out, unknown).
        if (o.FakeAgentList is not null)
            foreach (var cli in Catalog.Llms.Where(Accounts.Supports)) { vm.AccountsEditor(cli)?.ShowSampleStatus(cli); vm.AccountStatusChanged(cli); }
        // --fake-limit-change [seconds]: after --fake-limits, a changed reading caught `seconds` (default 1.2) into its animation (#234).
        if (o.FakeLimitChange) vm.ShowSampleLimitChange(double.TryParse(Value(Environment.GetCommandLineArgs(), "--fake-limit-change"), System.Globalization.CultureInfo.InvariantCulture, out var secs) ? secs : 1.2);
        // --fake-quota: two invented low-quota warnings (#211) through the real threshold check.
        if (o.FakeQuota) vm.ShowSampleQuota();
        // --fake-credits [reset] (#293, implies --fake-limits): codex's default account has used up its week and works on credits of
        // unknown amount; with reset it also has one free reset left, which the status popup offers.
        if (o.FakeCredits is { } credits) { if (!o.FakeLimits) vm.ShowSampleLimitsForAll(); vm.ShowSampleCredits(credits == "reset"); }
        // --fake-balance (#294, implies --fake-limits): codex's default account on credits with a known balance, claude's default account
        // with a spend limit in dollars, and fixed exchange rates for the config's currency; no network. #297: codex's account also has a
        // monthly credit limit (1,200 of 5,000 credits used).
        if (o.FakeBalance) { if (!o.FakeLimits && o.FakeCredits is null) vm.ShowSampleLimitsForAll(); vm.ShowSampleBalance(); }
        // --fake-usage-history (#349, implies --fake-limits): invented usage history for every tab's account, so --fake-peek shows the chart.
        if (o.FakeUsageHistory) { if (!o.FakeLimits && o.FakeCredits is null && !o.FakeBalance) vm.ShowSampleLimitsForAll(); vm.ShowSampleUsageHistory(); }
        // --fake-usage-today (#474, implies --fake-limits): a reading from before midnight for every claude and codex account, so the start
        // page's model gauges show today's part of each quota in its own colour; agy keeps no history (plain meters).
        if (Environment.GetCommandLineArgs().Contains("--fake-usage-today"))
        {
            if (!o.FakeLimits && o.FakeCredits is null && !o.FakeBalance && !o.FakeUsageHistory) vm.ShowSampleLimitsForAll();
            vm.ShowSampleUsageToday();
        }
        // --fake-update 0.3.0 shows the update prompt as an installed copy would see it, manual:0.3.0 as a copy
        // that cannot update itself (no network, screenshots only).
        if (o.FakeUpdate is { } fake) vm.Update.ShowFake(fake);
        if (Value(Environment.GetCommandLineArgs(), "--fake-maintenance-restart") is { } restartPhase) vm.MaintenanceRestart.ShowFake(restartPhase);
        // --fake-wsl-update and --fake-apt-update (#451, #454) combine into the one update prompt (#467) when both are given.
        var wslPhase = Value(Environment.GetCommandLineArgs(), "--fake-wsl-update");
        var aptPhase = Value(Environment.GetCommandLineArgs(), "--fake-apt-update");
        if (wslPhase is not null || aptPhase is not null) vm.SystemUpdate.ShowFake(wslPhase, aptPhase);
        // --fake-system-update-window confirm|run (#468): the update window over the main window, asking for confirmation of the faked
        // offers or showing the faked run or outcome; nothing runs.
        if (Value(Environment.GetCommandLineArgs(), "--fake-system-update-window") is { } updateWindow) vm.SystemUpdate.ShowFakeWindow(updateWindow);
        // --fake-update-phase downloading|unknown-size|stalled|installing|restarting|failed|network|done|not-applied (#331): the bar in
        // that phase of an update (to the --fake-update version, 0.3.0 by default) with invented numbers; nothing is downloaded or started.
        if (Value(Environment.GetCommandLineArgs(), "--fake-update-phase") is { } phase) vm.Update.ShowFakePhase(phase, o.FakeUpdate ?? "0.3.0");
        // --fake-starting (#383): Start all waiting for WSL, with its progress line and the button turned off; nothing starts.
        if (Environment.GetCommandLineArgs().Contains("--fake-starting")) vm.ShowSampleStarting();
        if (Environment.GetCommandLineArgs().Contains("--fake-old-wsl")) vm.SampleOldWslTab();
        // --fake-wsl-down (#389): a start blocked because WSL did not answer, with the banner, its actions and an invented diagnostic.
        if (Environment.GetCommandLineArgs().Contains("--fake-wsl-down"))
        {
            var mode = Value(Environment.GetCommandLineArgs(), "--fake-wsl-down");
            vm.ShowSampleWslDown(mode == "setup", mode == "runtime");
        }
        // --fake-denied shows the first tab with a denied agy command and the allow-rule offer.
        if (o.FakeDenied) vm.ShowSampleDenial();
        // --model-upgrades (#779): the real newer-model check on the config's tabs (and a models-cache.json beside it, #776).
        if (Environment.GetCommandLineArgs().Contains("--model-upgrades"))
        {
            ModelDiscovery.UseSaved();
            vm.CheckModelUpgrades();
        }
        // --fake-changed: the first AI tab runs a turn with another model than the chosen one (--window restart implies it).
        if (o.FakeChanged) vm.ShowSampleChange();
        // --fake-restartable N: the first N AI tabs have ended, so "Restart all" shows beside Start.
        if (o.FakeRestartable > 0) vm.ShowSampleRestartable(o.FakeRestartable);
        // --fake-setup [cli|wsl|alias]: the setup bar with codex and agy missing, WSL missing, or the full-auto alias offer.
        if (o.FakeSetup == "alias") vm.ShowSampleAlias();
        else if (o.FakeSetup is { } setup) vm.ShowSampleSetup(wslMissing: setup == "wsl");
        // --fake-optimization shows the WSL optimization banner on the main page.
        if (o.FakeOptimization) vm.Optimization.ShowFakeUnoptimized(selectedGb: o.FakeMemoryCap, savedGb: o.FakeMemorySaved);
        // --fake-status "text" shows a status line message as normal, error:text as an error (screenshots only).
        if (o.FakeStatus is { } st)
        {
            // An error is shown as a failed start: the banner with Retry and the terminal settings.
            if (st.StartsWith("error:")) vm.ShowError(ErrorKind.Launch, st[6..], retry: () => { });
            else vm.ShowStatus(st);
        }
        // --fake-system-voices none|en|sv,en (#705): the system voices' inventory in Settings → AI assistance; the real one is never
        // checked in a screenshot, and without the option every system voice counts as installed.
        var systemVoices = Value(Environment.GetCommandLineArgs(), "--fake-system-voices") is { } voiceList ? voiceList == "none" ? "" : voiceList : "sv,en";
        IReadOnlySet<string> fakeSystemVoices = systemVoices.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        vm.ListSystemVoices = _ => Task.FromResult<IReadOnlySet<string>?>(fakeSystemVoices);
        // --fake-voice-os windows|mac|linux (#705): that platform's install help and Windows' speech settings button.
        if (Value(Environment.GetCommandLineArgs(), "--fake-voice-os") is { } voiceOs)
        {
            SystemVoices.ShowWindows = voiceOs == "windows";
            SystemVoices.ShowMac = voiceOs == "mac";
        }
        // --fake-speech-notice system|embedded (#705): the main window's notice that read-aloud found no Swedish voice.
        if (Value(Environment.GetCommandLineArgs(), "--fake-speech-notice") is { } speechNotice)
            vm.ShowMissingVoiceNotice(speechNotice == "embedded" ? EmbeddedSpeechVoices.Embedded : EmbeddedSpeechVoices.System, "sv");
        // --fake-speech-preview playing|missing (#722): Provlyssna while the voice starts, or its error when the voice is not downloaded.
        if (Value(Environment.GetCommandLineArgs(), "--fake-speech-preview") is { } preview)
        {
            vm.Speak = (_, _, _) => preview == "playing" ? new TaskCompletionSource<SpeechResult>().Task : Task.FromResult(SpeechResult.NotPrepared);
            vm.PreviewSpeech();
        }
        // --fake-voice-models (#719): invented download states, so Settings → Voice and AI assistance show the Remove buttons.
        if (Environment.GetCommandLineArgs().Contains("--fake-voice-models")) SampleVoiceModels.Install();
        // --fake-speech-incomplete (#774): the English embedded voices prepared once but missing their model file.
        if (Environment.GetCommandLineArgs().Contains("--fake-speech-incomplete")) SampleVoiceModels.InstallIncompleteSpeech();
        // --fake-speech-download (#721): the Swedish embedded voice mid-download, as Settings → AI assistance shows it.
        if (Environment.GetCommandLineArgs().Contains("--fake-speech-download")) _ = SampleVoiceModels.StartSpeechDownload(vm);
        if (!Windows.TryGetValue(o.Window, out var make))
            throw new ArgumentException($"Unknown --window '{o.Window}' ({WindowNames})");
        Window window = make(o, vm, app);
        if (window is SettingsWindow sw)
        {
            // --section behavior|notifications|quota|updates|currency|experimental|terminal (#731): General's left-hand page.
            if (o.Tab is "general" or "allmant")
                sw.ShowGeneral(o.Section is null ? SettingsWindow.GeneralBehavior
                    : SettingsWindow.GeneralSectionFor(o.Section) ?? throw new ArgumentException($"Unknown --section '{o.Section}' for --tab general"));
            else if (o.Tab is "optimization" or "optimering")
            {
                sw.SelectedTabIndex = 2;
                vm.Optimization.ShowFakeUnoptimized(selectedGb: o.FakeMemoryCap, savedGb: o.FakeMemorySaved);
                SampleReclaim(vm, o.FakeMemoryReclaim);
                sw.SelectedOptimizationSectionIndex = o.Section switch { "limit" => 1, "environment" => 2, "context" or "compact" => 3, _ => 0 };
                if (o.FakeMemoryState is { } state)
                {
                    const long gb = 1024L * 1024 * 1024;
                    vm.Optimization.SetMemorySnapshot(state switch
                    {
                        "empty" => new(WslMemoryState.NotRunning, null, null, null, null, TimeSpan.Zero, 0),
                        "single" => new(WslMemoryState.Available, 12 * gb, 12 * gb, 12 * gb, 12 * gb, TimeSpan.Zero, 1),
                        "partial" => new(WslMemoryState.Available, 12 * gb, 10 * gb, 8 * gb, 12 * gb, TimeSpan.FromMinutes(2), 5),
                        "stale" => new(WslMemoryState.Stale, null, 10 * gb, 8 * gb, 12 * gb, TimeSpan.FromMinutes(2), 5),
                        "legacy" => new(WslMemoryState.LegacyProcess, null, null, null, null, TimeSpan.Zero, 0),
                        "outside" => new(WslMemoryState.Available, 70 * gb, 55 * gb, 40 * gb, 70 * gb, TimeSpan.FromMinutes(30), 61),
                        _ => throw new ArgumentException("Unknown --fake-memory-state: " + state),
                    });
                }
            }
            else if (o.Tab is "appearance" or "utseende") sw.SelectedTabIndex = 3;
            else if (o.Tab is "agents" or "agenter")
            {
                vm.ShowSampleAgents(localClisMissing: o.Section == "missing" || o.Section?.Contains("-missing", StringComparison.Ordinal) == true,
                    codexConfigMismatch: o.Section == "codex-config");
                const long gib = LocalModelAdvice.GiB;
                vm.Setup.HardwareAdvice.SetSnapshot(new(16 * gib, 3 * gib, "Example CPU", 8, [new("Example GPU", 8 * gib, 6 * gib)]));
                sw.SelectedTabIndex = 4;
                if (o.Section is { } agentSection)
                {
                    sw.SelectedAgentCli = agentSection.Split('-')[0];
                    if (vm.Setup.SelectedAgent is { } agent)
                    {
                        agent.Section = agentSection.EndsWith("-accounts") ? 3 : agentSection.EndsWith("-compact") ? 2 : agentSection.EndsWith("-permissions") || agentSection.EndsWith("-config") ? 1 : 0;
                        if (agentSection.EndsWith("-accounts")) agent.Accounts?.ShowSampleStatus(agent.Cli);
                        // --fake-limits: invented plan limits on the Accounts page (#199); no account file is read.
                        if (agentSection.EndsWith("-accounts") && (o.FakeLimits || o.FakeBalance)) agent.Accounts?.ShowSampleLimits(agent.Cli);
                        if (agentSection.EndsWith("-accounts") && o.FakeBalance) vm.ShowSampleBalance();
                        var profile = agentSection.EndsWith("-cpu") ? "cpu7b" : agentSection.EndsWith("-gpu") ? "gpu35b" : "none";
                        agent.Advice.Profile = agent.Advice.Profiles.FirstOrDefault(p => p.Id == profile) ?? agent.Advice.Profiles[0];
                    }
                }
            }
            else if (o.Tab is "appearance" or "utseende") sw.SelectedTabIndex = 3;
            else if (o.Tab is "projects" or "projekt") sw.SelectedTabIndex = 0;
            else if (o.Tab is "voice" or "rost") sw.SelectedTabIndex = 5;
            else if (o.Tab is "assistant" or "ai-assistans")
            {
                sw.SelectedTabIndex = SettingsWindow.AssistantTabIndex;
                // --section read-aloud (#705): scrolled to the end of Read aloud, as the missing-voice notice opens it.
                if (o.Section == "read-aloud") sw.Opened += (_, _) => { sw.UpdateLayout(); sw.ShowReadAloud(); sw.UpdateLayout(); };
            }
            else if (o.FakeSetup is not null && o.Tab is null) sw.SelectedTabIndex = SettingsWindow.GeneralTabIndex;
        }
        // Room below the first rows for the status popup.
        if (o.FakePeek is not null) window.Height = 820;
        if (o.FakeTitleBar && window is MainWindow titleWindow) titleWindow.EnableFakeTitleBar();
        if (o.Width is { } shotWidth) window.Width = Math.Max(window.MinWidth, shotWidth);
        if (o.Height is { } shotHeight) window.Height = Math.Max(window.MinHeight, shotHeight);
        window.Show();
        if (window is ZoomableWindow zoomed && Environment.GetCommandLineArgs().Contains("--fake-zoom")) zoomed.ShowZoomBadge(forScreenshot: true);
        // The orchestra check runs in the background; give it a moment so the toggles show their real state.
        for (var i = 0; i < 40 && vm.Tabs.Any(t => t.HasOrkester is null && t.Directory.Trim() != ""); i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(50);
        }
        if (o.FakeOrchestraIdle) vm.ShowSampleOrchestraIdle();
        // --fake-command-list [N]: invented start commands (#255) for every row, no discovery runs.
        if (o.FakeCommandList is not null) vm.ShowSampleCommands();
        // --fake-long-status: the longest fixed status texts, with the orchestra column shown (#152).
        if (o.FakeLongStatus) vm.ShowSampleLongStatus();
        // --fake-dots: one row per status dot shape (#222): working at low/medium/high CPU (#286), busy, waiting, watching, starting, failed, closed.
        if (o.FakeDots) vm.ShowSampleDots();
        // --fake-hint [id] (#533, #537): the page's shortcut hint with that id (ShortcutHints; the first when left out), its colours
        // --fake-hint-phase <0-1> across it. The first running sample tab counts as an open terminal.
        if (Environment.GetCommandLineArgs().Contains("--fake-hint") && vm.Tabs.FirstOrDefault(t => t.IsRunning) is { } hintTab)
            hintTab.Track ??= new TabTrack("/sample/tab-lib.sh", "/sample", "sample-hint");
        // --fake-boost active (#739) shows the boost marker without the offer card over the terminal.
        if (Environment.GetCommandLineArgs() is var boostArgs && boostArgs.Contains("--fake-boost"))
            vm.ShowSampleBoost(activeOnly: Value(boostArgs, "--fake-boost") == "active");
        // --fake-resources (#322): working rows whose arc is coloured by the heavy resource: none, CPU, memory, both, both high, CPU high.
        if (o.FakeResources || o.FakeResourceHistory is not null) vm.ShowSampleResources();
        // --fake-approval (#295): the second AI row's claude waits for approval (the "!" badge); combine with --fake-peek 1 for its popup.
        if (o.FakeApproval) vm.ShowSampleApproval();
        // --fake-restarting (#310): the first AI row waits for its restarted CLI ("Restarting…", no ↻); the second has ended and offers ↻ (#319).
        if (o.FakeRestarting) vm.ShowSampleRestarting();
        // --fake-focus (#302): the last claude row is the active tab (accent tint and outline) and shows "You're typing…".
        if (o.FakeFocus) vm.ShowSampleFocus();
        // --fake-new-subtab: the first group's last subtab never opened, as if created while the others run (#198).
        var newSubTab = o.FakeNewSubTab ? vm.ShowSampleNewSubTab() : null;
        // --fake-rename [N]: the Nth visible row in rename mode (#258), its name selected, as after Rename… or F2. Nothing is saved.
        if (o.FakeRename is { } renameRow && window is MainWindow renameWindow && vm.VisibleTabs.ElementAtOrDefault(renameRow) is { } renaming)
            renameWindow.BeginRename(renaming);
        // --fake-channel status|question|answered|cancelled|stale-status (#249): invented agent statuses and questions in a temporary
        // session, the question panel open (question), after the answer was written (answered), or statuses that no longer
        // describe their tabs (stale-status, #288). A closed tab's question is removed as stale (#328), so it shows no badge.
        string? channelRoot = null;
        TabViewModel? questionRow = null;
        if (o.FakeChannel is { } channel) (channelRoot, questionRow) = vm.ShowSampleChannel(channel switch
        {
            "new-status" => "status", "receipt" => "answered", _ => channel,
        });
        // --fake-monitor [long|compact] (#666, #678): AI monitoring on with an invented summary as its notice (about 380 characters with long, to
        // show it wraps whole), the summary button and the marker on the second AI sample tab; nothing is read, no assistant runs and no
        // notification is shown.
        if (Environment.GetCommandLineArgs() is var monitorArgs && monitorArgs.Contains("--fake-monitor"))
            vm.ShowSampleMonitor(longText: Value(monitorArgs, "--fake-monitor") == "long",
                compact: Value(monitorArgs, "--fake-monitor") == "compact");
        // --fake-monitor-hover [muted|focus] (#732, with --fake-monitor): read-aloud on in Settings and the summary opened as under the
        // pointer, with the speaker button next to the star; muted shows it after muting, focus with keyboard focus. Nothing is spoken.
        var monitorHover = Environment.GetCommandLineArgs() is var hoverArgs && hoverArgs.Contains("--fake-monitor-hover") ? Value(hoverArgs, "--fake-monitor-hover") ?? "" : null;
        if (monitorHover is not null) vm.ShowSampleSpeechMute(muted: monitorHover == "muted");
        // --fake-save-notice (#275, implies --fake-channel status): codex's 5 h window falls to 0.8 % left; the running codex tabs get
        // the save notice through the real path, and the first one's agent has read it.
        if (o.FakeSaveNotice) vm.ShowSampleSaveNotice();
        // --fake-usage-view [N] (#350, implies --fake-usage-history): the usage detail view of the Nth running or failed sample tab (as for
        // --fake-peek), shown in place of the main page as a click on its usage meters opens it.
        if (o.FakeUsageView is { } usageRow && window is MainWindow usageWindow && vm.ShowSamplePeek(usageRow) is { } usageTab)
        {
            usageWindow.OpenUsageDetail(usageTab, sample: true);
            usageWindow.UsageDetailModel?.ShowSampleTokens();
        }
        if (o.FakeResourceHistory is { } resources && window is MainWindow resourceWindow && vm.ShowSamplePeek(0) is { } resourceTab)
        {
            ShowSampleResourceHistory(resourceTab, resources);
            resourceWindow.OpenUsageDetail(resourceTab, showResourceHistory: true, sample: true);
            if (o.FakeResources) resourceWindow.UsageDetailModel?.ShowSampleHistory();
        }
        // --fake-tab-issues (#790): the first tabs work on invented issues, with and without a known progress.
        if (Environment.GetCommandLineArgs().Contains("--fake-tab-issues")) ShowSampleTabIssues(vm);
        if (Environment.GetCommandLineArgs().Contains("--fake-tab-messages")) vm.ShowSampleTabMessages();
        if (o.FakeAccountStatistics is { } stats && window is MainWindow statsWindow)
            ShowSampleAccountStatistics(vm, statsWindow, stats);
        // --fake-terminal-view [N|nomirror] (#367): the embedded terminal view of the Nth running or failed sample tab (as for --fake-peek)
        // in place of the main page, showing an invented agent screen through the real emulator; nomirror shows the first such tab's
        // message for a tab without a mirror. No tab is read or typed into. --fake-terminal-file <file> plays that recorded terminal output
        // (raw bytes, e.g. a tab's tabN.screen without its 128-byte header) at 100 x 30 instead of the invented screen. With
        // --fake-channel status|question the terminal shows the tab's channel status and open question (#386, #597).
        if (Environment.GetCommandLineArgs() is var termArgs && (termArgs.Contains("--fake-terminal-view") || termArgs.Contains("--fake-terminal-layout")) && window is MainWindow termWindow)
        {
            var which = Value(termArgs, "--fake-terminal-view");
            var fakeLayout = Value(termArgs, "--fake-terminal-layout");
            if (fakeLayout is not null)
            {
                var spec = TerminalLayout.Get(fakeLayout);
                vm.SetSampleTerminalLayout(spec.Id);
                // --fake-auto-layout id (#436): the view grown to that layout after a resize, with enough running tabs to fill it.
                if (Value(termArgs, "--fake-auto-layout") is { } grown && TerminalLayout.Get(grown).PaneCount > spec.PaneCount)
                    spec = TerminalLayout.Get(grown);
                // Ensure enough enabled tabs are marked running so multi-pane screenshots fill their panes cleanly.
                var runningCount = vm.Tabs.Count(t => t.HasOpenTerminal);
                // #432: a sample tab needs a (sample) track to count as an open terminal; keep a sample tab's state, so --fake-resources
                // still shows its working arc in the pane header.
                foreach (var t in vm.Tabs.Where(t => t.Enabled && !t.HasOpenTerminal))
                {
                    if (runningCount >= spec.PaneCount) break;
                    t.LaunchedAs ??= t.ToConfig(forLaunch: true);
                    t.Track ??= new TabTrack("/sample/tab-lib.sh", "/sample", "sample-pane-" + runningCount);
                    if (!t.IsRunning) t.SetState(TabState.Running, null, activity: Activity.Idle);
                    runningCount++;
                }
            }
            if ((questionRow ?? vm.ShowSamplePeek(int.TryParse(which, out var termRow) ? termRow : 0)) is { } termTab)
            {
                // --fake-context waiting|question|confirm (#398): the tab busy with Rensa waiting for it to become idle, the question a click
                // on Rensa asks on a busy tab, or an idle tab's Rensa confirmation (drawn below the group at the capture).
                if (Value(termArgs, "--fake-context") is { } context)
                {
                    termTab.SetState(TabState.Running, null, activity: context == "confirm" ? Activity.Idle : Activity.Busy);
                    if (context == "waiting") termTab.QueueContextCommand(ContextCommand.ClearKind);
                }
                var sampleCols = fakeLayout is not null && TerminalLayout.Get(fakeLayout).Columns > 1 ? 82 : TerminalSample.Cols;
                // --fake-ctrl-links (#475): the pane shows invented agent output with every kind of link (see before the capture).
                var recordedBytes = Value(termArgs, "--fake-terminal-file") is { } recorded ? File.ReadAllBytes(recorded)
                    : termArgs.Contains("--fake-ctrl-links") ? System.Text.Encoding.UTF8.GetBytes(TerminalSample.LinkScreen(sampleCols)) : null;
                var variant = 0;
                var sampleLoading = which is "loading" or "starting" ? "starting" : which is "restarting" or "updating" ? which : null;
                if (termArgs.Contains("--fake-issueflow")) termWindow.SetIssueflowEnabled(true);
                termWindow.OpenTerminalView(termTab, t => TerminalViewModel.Sample(t, noMirror: which == "nomirror", recordedBytes, sampleVariant: variant++, cols: sampleCols, loading: sampleLoading));
                if (o.FakeChannel == "new-status")
                {
                    var message = Loc.Language == "sv" ? "Kör integrationstesterna (steg 3 av 5)" : "Running integration tests (step 3 of 5)";
                    var status = new AgentStatus(AgentState.Working, message, vm.Clock().ToUnixTimeMilliseconds(), ActiveIssues: 3);
                    termTab.SetChannel(termTab.Channel with { Status = status });
                }
                if (which == "shell") termWindow.ShowPaneShell(0, PaneShellSession.Choices[0], sample: true);
                if (Value(termArgs, "--fake-auto-layout") is { } autoLayout) termWindow.ShowSampleAutoLayout(autoLayout);
                if (termArgs.Contains("--fake-webpage") && termWindow.TerminalPaneModels.Count > 1)
                    termWindow.ShowPaneWebpage(1);
                // --fake-issueflow-pane N (#780): pane N (0-based) shows Issueflow, for its header and drag handle.
                if (int.TryParse(Value(termArgs, "--fake-issueflow-pane"), out var issueflowPane) && issueflowPane >= 0
                    && issueflowPane < termWindow.TerminalPaneModels.Count)
                    termWindow.ShowPaneIssueflow(issueflowPane, sample: true);
                if (termArgs.Contains("--fake-statistics") && termWindow.TerminalPaneModels.Count > 1)
                {
                    foreach (var other in vm.Tabs.Where(t => t.IsRunning).Skip(termWindow.TerminalPaneModels.Count - 1))
                        other.SetState(TabState.Running, null, activity: Activity.Idle);
                    ShowSampleResourceHistory(termTab, "wsl");
                    // #725: with --fake-limits, invented quota history for every tab's account, so the pane's quota chart shows.
                    if (o.FakeLimits && !o.FakeUsageHistory) vm.ShowSampleUsageHistory();
                    termWindow.ShowPaneStatistics(termWindow.TerminalPaneModels.Count - 1, sample: true);
                    // --fake-quota-tab N (#725): the quota chart filtered to the Nth tab of its Tab list (1: the first tab).
                    if (int.TryParse(Value(termArgs, "--fake-quota-tab"), out var quotaTab) && termWindow.TerminalPaneModels[^1]?.Statistics?.Quota is { } quota
                        && quotaTab > 0 && quotaTab < quota.Tabs.Count)
                        quota.SelectedTab = quota.Tabs[quotaTab];
                }
                // --fake-maximized [N] (#532): pane N (default the focused one) of the multi-pane layout is maximized.
                if (termArgs.Contains("--fake-maximized")) termWindow.TerminalViewControl.ToggleMaximizedPane(int.TryParse(Value(termArgs, "--fake-maximized"), out var maxPane) ? maxPane : null);
                // --fake-pane-drag S:T (#616, with --fake-terminal-layout): pane S being dragged over pane T (0-based), as mid-drag; S:out (#771) outside the window.
                if (Value(termArgs, "--fake-pane-drag")?.Split(':') is [var outFrom, "out"] && int.TryParse(outFrom, out var outSource))
                    termWindow.TerminalViewControl.SetDragState(outSource, null, outside: true);
                if (Value(termArgs, "--fake-pane-drag")?.Split(':') is [var dragFrom, var dragTo] && int.TryParse(dragFrom, out var dragSource) && int.TryParse(dragTo, out var dragTarget))
                    termWindow.TerminalViewControl.SetDragState(dragSource, dragTarget);
                // --fake-turned-off [N] (#466, #476): pane N's tab (default the focused one) was just turned off with ⋮ Stäng av: the
                // pane shows its empty state at once while the tab's save turn goes on.
                if (termArgs.Contains("--fake-turned-off")) termWindow.ShowSampleTurnedOff(int.TryParse(Value(termArgs, "--fake-turned-off"), out var offPane) ? offPane : null);
            }
            // --fake-paste-notice (#396): the notice of a paste that sent nothing, as for an image pasted into an aider tab.
            if (termArgs.Contains("--fake-paste-notice")) termWindow.TerminalModel?.ShowSampleNotice(Loc.Format("terminal.paste.unsupported", Loc.Display("llm", "aider")));
            // Render the live question layer in place, including the dimmed panes around it.
            if (o.FakeChannel == "question" && questionRow is not null)
                termWindow.OpenQuestionInTerminalView(questionRow);
            questionRow = null;
            // --fake-pane-usage [N|quota] (#482): pane N's (0: the first) status dot clicked, so the usage detail page with the tab's
            // invented resource history shows over the terminal view, which waits behind it; quota: the first pane's usage meters instead.
            if (termArgs.Contains("--fake-pane-usage") && Value(termArgs, "--fake-pane-usage") is var paneUsage
                && termWindow.TerminalViewControl.PaneViews.ElementAtOrDefault(int.TryParse(paneUsage, out var usagePane) ? usagePane : 0) is { Model.Tab: { } paneTab } pane)
            {
                var quota = paneUsage == "quota";
                if (!quota) ShowSampleResourceHistory(paneTab, "linux");
                termWindow.OpenUsageDetail(paneTab, pane.FindControl<StatusPeekButton>(quota ? "UsageCell" : "StatusDotHost"), Avalonia.Input.NavigationMethod.Pointer,
                    showResourceHistory: !quota, sample: true);
                if (quota) termWindow.UsageDetailModel?.ShowSampleTokens();
                else if (o.FakeResources) termWindow.UsageDetailModel?.ShowSampleHistory();
            }
        }
        // --fake-fullscreen (#404): puts the main window into borderless fullscreen (hiding any custom title bar and showing the top-right exit-fullscreen button).
        if (o.FakeFullScreen && window is MainWindow fullWindow) fullWindow.SetFullScreen(true);
        // --fake-thumbnail [N] (#429): the Nth running or failed sample tab (as for --fake-peek) is hovered: its row highlighted and its
        // preview open, showing the invented agent screen through the real emulator; --fake-thumbnail-state starting|empty|nomirror shows
        // the preview of a starting tab, of a blank screen or of a tab without a mirror instead. No tab is read.
        TabViewModel? thumbTab = null;
        var thumbArgs = Environment.GetCommandLineArgs();
        if (thumbArgs.Contains("--fake-thumbnail") && vm.ShowSamplePeek(int.TryParse(Value(thumbArgs, "--fake-thumbnail"), out var thumbRow) ? thumbRow : 0) is { } thumbFound)
        {
            thumbTab = thumbFound;
            var state = Value(thumbArgs, "--fake-thumbnail-state");
            thumbTab.Track ??= new TabTrack("/sample/tab-lib.sh", "/sample", "sample-preview");
            TerminalThumbnail.SampleModels = t => TerminalViewModel.Sample(t, noMirror: state == "nomirror",
                recording: state == "empty" ? [] : null, loading: state == "starting" ? "starting" : null);
        }
        try
        {
        Dispatcher.UIThread.RunJobs();
        if (monitorHover is not null && window is MainWindow hoverWindow)
        {
            vm.MonitorSummaryHover(true);
            Dispatcher.UIThread.RunJobs();
            hoverWindow.UpdateLayout();
            if (monitorHover == "focus") hoverWindow.MonitorToast.Mute.Focus(Avalonia.Input.NavigationMethod.Tab);
        }
        if (Environment.GetCommandLineArgs() is var hintArgs && hintArgs.Contains("--fake-hint") && window is MainWindow hintWindow)
            hintWindow.ShowSampleHint(Value(hintArgs, "--fake-hint"), double.TryParse(Value(hintArgs, "--fake-hint-phase"), System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.InvariantCulture, out var hintPhase) ? hintPhase : 0.5);
        // #604: freeze one pass of the attention effect without changing the existing channel samples.
        if (o.FakeChannel is "new-status" or "receipt" && window is MainWindow notices)
        {
            notices.UpdateLayout();
            notices.FindControl<ShimmerText>("StatusMessage")!.Phase = 0.5;
            foreach (var line in notices.FindControl<ItemsControl>("Receipts")!.GetVisualDescendants().OfType<ShimmerText>())
                line.Phase = 0.5;
        }
        if (thumbTab is not null)
            foreach (var hotRow in window.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("row") && b.DataContext == thumbTab))
                hotRow.Classes.Add("hot");
        // --fake-box-hover [N] / --fake-box-focus [N] (#317, #406, #407): in the main list, the quiet boxes of the Nth visible row show
        // their frame and chevron as under the pointer (all three boxes) or with keyboard focus (the Model box); in the terminal view the
        // Nth visible pane's quiet tab switcher and agent/model button do (1-pane mode has one pane since #438).
        foreach (var (boxRow, cls) in new[] { (o.FakeBoxHover, "hot"), (o.FakeBoxFocus, "kbd") })
            if (boxRow is { } n0)
            {
                if (window.GetVisualDescendants().OfType<Button>().Where(c => c.Classes.Contains("agent-model-choice") && c.IsEffectivelyVisible).ElementAtOrDefault(n0) is { } agentBox
                    && agentBox.GetVisualAncestors().OfType<Grid>().FirstOrDefault(g => g.Classes.Contains("project-columns")) is { } rowGrid)
                {
                    agentBox.Classes.Add(cls);
                    foreach (var box in rowGrid.GetVisualDescendants().OfType<ComboBox>().Where(c => c.Classes.Contains("quiet")
                        && (cls == "hot" || (!c.Classes.Contains("agent-choice") && !c.Classes.Contains("start-command")))))
                        box.Classes.Add(cls);
                }
                else if (window.GetVisualDescendants().OfType<TerminalPaneView>().Where(p => p.IsEffectivelyVisible).ElementAtOrDefault(n0) is { } pane)
                {
                    if (cls == "hot" && pane.FindControl<ComboBox>("TabSwitch") is { } paneTab && paneTab.Classes.Contains("quiet"))
                        paneTab.Classes.Add(cls);
                    if (pane.FindControl<Button>("AgentButton") is { IsEffectivelyVisible: true } paneAgent && paneAgent.Classes.Contains("quiet"))
                        paneAgent.Classes.Add(cls);
                }
                else if (window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("agent-info") && b.Classes.Contains("quiet") && b.IsEffectivelyVisible).ElementAtOrDefault(n0) is { } agentBtn)
                    agentBtn.Classes.Add(cls);
            }
        for (var i = 0; i < 3; i++)
        {
            Thread.Sleep(30);
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        // --fake-ctrl-links (#475, with --fake-terminal-view or --fake-terminal-layout): Ctrl held with the pointer on the wrapped URL of
        // the focused pane's link sample: every link marked, the hovered one on both its lines. No key is pressed and nothing opens.
        if (Environment.GetCommandLineArgs().Contains("--fake-ctrl-links") && window is MainWindow { TerminalViewControl: { IsEffectivelyVisible: true } linkView })
        {
            linkView.TerminalCanvas.ShowSampleCtrl(TerminalSample.LinkHover);
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        // --fake-chart-hover F: one source per view at fraction F (0 to 1), with linked markers on the other visible charts.
        if (o.FakeChartHover is { } hoverAt && HoverCharts(window, hoverAt) > 0)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        if (AnimTime is { } animTime) RunAnimationsUntil(vm, window, animTime);
        // --fake-detached [id] (#761, with --fake-terminal-layout): the focused pane moved to a window of its own, which is captured instead
        // of the main window; with a layout id it shows that layout, its other panes taken from the main window's tabs. With
        // --fake-more-menu or --fake-shortcuts that menu is open in it.
        if (Environment.GetCommandLineArgs() is var detachArgs && detachArgs.Contains("--fake-detached") && window is MainWindow detachFrom)
        {
            WithDetachedWindow(detachFrom, Value(detachArgs, "--fake-detached"), detachArgs).Save(o.File);
            return 0;
        }
        var frame = window.CaptureRenderedFrame() ?? throw new InvalidOperationException("No frame was rendered");
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(o.File))!);
        // --fake-peek [N]: a tab's status popup open over the window.
        if (o.FakePeek is { } n && vm.ShowSamplePeek(n) is { } tab)
        {
            if (o.FakeResources) ShowSampleResourceHistory(tab, "linux");
            // --fake-show-unknown (#341): the popup a Show in terminal opens when it could not find the tab for certain.
            if (o.FakeShowUnknown) tab.ShowTerminalProblem = Loc.Format("tab.show.unknown.peek", tab.Name.Trim());
            (o.FakePeekPinned && window is MainWindow pinnedOwner ? WithPinnedStatusPopup(pinnedOwner, frame, tab) : WithStatusPopup(window, frame, tab)).Save(o.File);
        }
        // --fake-issue-tip with --fake-terminal-view and --fake-tab-issues: a sample board time, no WebView or GitHub.
        else if (Environment.GetCommandLineArgs().Contains("--fake-issue-tip"))
        {
            var title = window.GetVisualDescendants().OfType<PaneTitlePanel>().First(t => t.IsEffectivelyVisible && t.Issues?.Count > 0);
            title.ReadTime = (_, _) => Task.FromResult<string?>(Loc.Language == "sv" ? "≈ 12 min kvar" : "≈ 12 min left");
            var link = title.Children.OfType<Button>().First(b => b.Focusable);
            link.RaiseEvent(new Avalonia.Interactivity.CancelRoutedEventArgs(ToolTip.ToolTipOpeningEvent));
            WithToolTip(window, frame, link, (ToolTip)ToolTip.GetTip(link)!).Save(o.File);
        }
        else if (questionRow is not null && window is MainWindow main) WithQuestionPanel(main, frame, questionRow).Save(o.File);
        // --fake-agent-list [N]: the Nth row's Agent box open, with its agent and account entries (#194); in Settings (--tab assistant)
        // the AI assistant's picker (#670).
        else if (o.FakeAgentList is not null && window is SettingsWindow settingsWindow) WithAssistantPicker(settingsWindow).Save(o.File);
        else if (o.FakeAgentList is { } row) WithAgentList(window, frame, row).Save(o.File);
        // --fake-terminal-switch (#395, #416, with --fake-terminal-view or --fake-terminal-layout): the terminal view's tab switcher list open.
        else if (Environment.GetCommandLineArgs().Contains("--fake-terminal-switch") && window.GetVisualDescendants().OfType<ComboBox>().FirstOrDefault(c => c.Name == "TabSwitch" && c.IsEffectivelyVisible) is { } switchBox)
            WithOpenList(window, frame, switchBox, "tab switch list").Save(o.File);
        else if (Environment.GetCommandLineArgs().Contains("--fake-shell-menu") && window.GetVisualDescendants().OfType<ComboBox>().FirstOrDefault(c => c.Name == "ShellSwitch" && c.IsEffectivelyVisible) is { } shellBox)
            WithOpenList(window, frame, shellBox, "shell list").Save(o.File);
        // --fake-context question|confirm (#398, with --fake-terminal-view): Rensa's question open below the group.
        else if (Value(Environment.GetCommandLineArgs(), "--fake-context") is "question" or "confirm"
            && window is MainWindow { TerminalViewControl: { IsEffectivelyVisible: true, DataContext: TerminalViewModel ctxModel } ctxView })
            WithContextQuestion(window, frame, ctxView, ctxModel).Save(o.File);
        // --fake-agent-menu (#394, with --fake-terminal-view): the header's agent and model menu open.
        else if (Environment.GetCommandLineArgs().Contains("--fake-agent-menu") && window is MainWindow { TerminalViewControl: { IsEffectivelyVisible: true } menuView })
            WithAgentMenu(window, frame, menuView).Save(o.File);
        // --fake-layout-menu (#399, with --fake-terminal-view or --fake-terminal-layout): the Layout dropdown open with miniature thumbnails.
        else if (Environment.GetCommandLineArgs().Contains("--fake-layout-menu") && window is MainWindow { TerminalViewControl: { IsEffectivelyVisible: true } layoutView })
            WithLayoutMenu(window, frame, layoutView).Save(o.File);
        // --fake-more-menu [N] (#433, with --fake-terminal-view or --fake-terminal-layout): the header's ⋮ More actions menu open (Rensa,
        // Sammanfatta, Stäng av), in multi-pane mode the Nth pane's (0: the first).
        else if (Environment.GetCommandLineArgs() is var moreArgs && moreArgs.Contains("--fake-more-menu")
            && window is MainWindow { TerminalViewControl: { IsEffectivelyVisible: true } moreView })
            WithMoreMenu(window, frame, moreView.PaneViews.ElementAtOrDefault(int.TryParse(Value(moreArgs, "--fake-more-menu"), out var morePane) ? morePane : 0)
                ?? moreView.FocusedPaneView ?? throw new InvalidOperationException("The terminal view shows no pane")).Save(o.File);
        // --fake-shortcuts (#405, with --fake-terminal-view or --fake-terminal-layout): the keyboard shortcuts flyout open.
        else if (Environment.GetCommandLineArgs().Contains("--fake-shortcuts") && window is MainWindow { TerminalViewControl: { IsEffectivelyVisible: true } shortcutsView })
            WithShortcuts(window, frame, shortcutsView).Save(o.File);
        // --fake-open-list N (#470, e.g. with --fake-account-statistics or --fake-usage-view): the Nth visible dropdown's list open.
        else if (Value(Environment.GetCommandLineArgs(), "--fake-open-list") is { } openList && int.TryParse(openList, out var openIndex))
            WithOpenList(window, frame, window.GetVisualDescendants().OfType<ComboBox>().Where(c => c.IsEffectivelyVisible).ElementAt(openIndex), "dropdown list").Save(o.File);
        // --fake-command-list [N]: the Nth row's start command list open (#255).
        else if (o.FakeCommandList is { } commandRow)
            WithOpenList(window, frame, window.GetVisualDescendants().OfType<ComboBox>().Where(c => c.Classes.Contains("start-command") && c.IsEffectivelyVisible).ElementAt(commandRow), "start command list").Save(o.File);
        // --fake-row-menu [N]: the Nth visible row's ⋯ menu open (default: the --fake-new-subtab row, else the first).
        else if (thumbTab is not null && window is MainWindow previewOwner) WithRowPreview(previewOwner, frame, thumbTab).Save(o.File);
        else if (o.FakeRowMenu is { } menuRow)
            WithRowMenu(window, frame, menuRow >= 0 ? menuRow : newSubTab is not null ? vm.VisibleTabs.ToList().IndexOf(newSubTab) : 0).Save(o.File);
        else frame.Save(o.File);
        // --check-clipping: every text that ends in "…" because it did not fit is printed, and the exit code is 3 (#152).
        if (o.CheckClipping)
        {
            var clipped = window.GetVisualDescendants().OfType<TextBlock>()
                .Where(t => t.IsEffectivelyVisible && t.TextTrimming != Avalonia.Media.TextTrimming.None
                    && t.TextLayout.TextLines.Any(l => l.HasCollapsed))
                .Select(t => t.Text).ToList();
            // The compact status column (#209) clips its cell: the indicator and the row actions (↻ / Continue or Start, #330) must fit in it side by side.
            // Each part is measured unconstrained, as the cell's star column would otherwise squeeze the indicator to nothing.
            foreach (var cell in window.GetVisualDescendants().OfType<Grid>().Where(g => g.Classes.Contains("status-cell") && g.IsEffectivelyVisible).ToList())
            {
                var needed = 0.0;
                foreach (var part in cell.Children.Where(c => c.IsVisible))
                {
                    part.Measure(Size.Infinity);
                    needed += part.DesiredSize.Width;
                }
                if (needed > cell.Bounds.Width + 0.5)
                    clipped.Add($"status column ({needed:0} > {cell.Bounds.Width:0} px): {(cell.DataContext as TabViewModel)?.StatusText}");
            }
            foreach (var text in clipped) Console.WriteLine("clipped: " + text);
            if (clipped.Count > 0) return 3;
        }
        return 0;
        }
        finally
        {
            if (channelRoot is not null) try { Directory.Delete(channelRoot, true); } catch (IOException) { }
        }
    }

    /// <summary>
    /// --anim-time: starts the working dots' animations now and lets them run for <paramref name="ms"/> milliseconds. The headless
    /// animation clock follows real time: an animation's time 0 is the first render pass after it starts, so the wait is measured
    /// from that pass, and the capture's own pass follows within a few milliseconds. Each arc's angle is printed to stderr beside
    /// the angle its period predicts, so a series of screenshots can be checked against the levels' paces.
    /// </summary>
    private static void RunAnimationsUntil(MainViewModel vm, Window window, double ms)
    {
        AnimRunning = true;
        AnimationPace.Restart();
        foreach (var tab in vm.Tabs) tab.RaiseStatusSpins();
        // Headless, a render pass that changes nothing else waits for the compositor forever and the animation clock stalls;
        // invalidating the window each frame keeps the passes coming, as a real render loop's steady frames do.
        void Frame()
        {
            window.InvalidateVisual();
            Dispatcher.UIThread.RunJobs();
            AnimationPace.Tick();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
        }
        Frame();
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (clock.Elapsed.TotalMilliseconds < ms)
        {
            Thread.Sleep(Math.Clamp((int)(ms - clock.Elapsed.TotalMilliseconds) - 1, 0, 16));
            Frame();
        }
        var ran = clock.Elapsed.TotalMilliseconds;
        var arcs = window.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Path>()
            .Where(p => p.Classes.Contains("status-spin") && p.IsEffectivelyVisible && p.DataContext is TabViewModel)
            .Select(p => (Tab: (TabViewModel)p.DataContext!, Angle: (p.RenderTransform as Avalonia.Media.RotateTransform)?.Angle ?? 0))
            .Select(a => $"{a.Tab.Name} {a.Tab.StatusLevel.ToString().ToLowerInvariant()} {a.Angle:0}° (expected {360 * ran / 1000 / a.Tab.StatusDotSpin.Seconds % 360:0}°)");
        Console.Error.WriteLine($"anim-time {ms:0} ms: animations ran {ran:0} ms; " + string.Join(", ", arcs));
    }

    /// <summary>Opens the question panel of <paramref name="tab"/>'s badge (#249) and draws it onto the window frame below the badge.</summary>
    private static Bitmap WithQuestionPanel(MainWindow window, Bitmap frame, TabViewModel tab)
    {
        var badge = window.QuestionBadge(tab) ?? throw new InvalidOperationException("The row has no question badge");
        window.ShowQuestions(badge, tab);
        for (var i = 0; i < 3; i++)
        {
            Thread.Sleep(30);
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        var panel = window.QuestionPanel ?? throw new InvalidOperationException("The question panel did not open");
        panel.UpdateLayout();
        var (panelFrame, size) = PopupFrame(panel, frame);
        if (size.Width <= 0) throw new InvalidOperationException("The question panel did not open");
        var corner = badge.TranslatePoint(new Point(0, badge.Bounds.Height), window) ?? default;
        // The panel's surface has a 16 px margin for its shadow; line its edge up with the badge.
        var x = Math.Max(8, Math.Min(corner.X - 16, window.ClientSize.Width - size.Width - 8));
        var y = Math.Max(8, Math.Min(corner.Y - 10, window.ClientSize.Height - size.Height - 8));
        var result = new RenderTargetBitmap(frame.PixelSize, frame.Dpi);
        using (var ctx = result.CreateDrawingContext())
        {
            ctx.DrawImage(frame, new Rect(frame.Size));
            ctx.DrawImage(panelFrame, new Rect(new Point(x, y), size));
        }
        return result;
    }

    /// <summary>
    /// Renders an open popup as it shows (#588): headless, a popup opens in the window's overlay layer, in a host that scales it to
    /// the window zoom (<see cref="PopupZoom"/>); the host is rendered, so the composited popup has the zoomed size.
    /// </summary>
    private static (Bitmap Image, Size Size) PopupFrame(Control content, Bitmap frame)
    {
        var host = content.GetVisualAncestors().OfType<Avalonia.Controls.Primitives.OverlayPopupHost>().FirstOrDefault() as Control ?? content;
        host.UpdateLayout();
        var size = host.Bounds.Size;
        var image = new RenderTargetBitmap(new PixelSize(Math.Max(1, (int)Math.Ceiling(size.Width * frame.Dpi.X / 96)), Math.Max(1, (int)Math.Ceiling(size.Height * frame.Dpi.Y / 96))), frame.Dpi);
        image.Render(host);
        return (image, size);
    }

    /// <summary>Opens row <paramref name="row"/>'s menu as its ⋯ does and draws it onto the window frame below the button.</summary>
    private static Bitmap WithRowMenu(Window window, Bitmap frame, int row)
    {
        var border = window.GetVisualDescendants().OfType<Border>().Where(b => b.Classes.Contains("row")).ElementAt(row);
        var more = border.GetVisualDescendants().OfType<Button>().Last(b => b.Classes.Contains("icon") && b.IsEffectivelyVisible);
        var menu = border.ContextMenu ?? throw new InvalidOperationException("The row has no menu");
        menu.PlacementTarget = more;
        menu.Open(border);
        for (var i = 0; i < 3; i++)
        {
            Thread.Sleep(30);
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        menu.UpdateLayout();
        var (menuFrame, size) = PopupFrame(menu, frame);
        if (size.Width <= 0) throw new InvalidOperationException("The row menu did not open");
        var corner = more.TranslatePoint(new Point(more.Bounds.Width, more.Bounds.Height), window) ?? default;
        var x = Math.Max(8, Math.Min(corner.X - size.Width, window.ClientSize.Width - size.Width - 8));
        var y = Math.Max(8, Math.Min(corner.Y + 2, window.ClientSize.Height - size.Height - 8));
        var result = new RenderTargetBitmap(frame.PixelSize, frame.Dpi);
        using (var ctx = result.CreateDrawingContext())
        {
            ctx.DrawImage(frame, new Rect(frame.Size));
            ctx.DrawImage(menuFrame, new Rect(new Point(x, y), size));
        }
        menu.Close();
        return result;
    }

    /// <summary>Render the same detached chooser opened by the main row or terminal header.</summary>
    private static Bitmap WithAgentList(Window window, Bitmap frame, int row)
    {
        ModelDiscovery.UseSaved(); // a models-cache.json beside the example config shows discovered models (#776)
        var main = (MainWindow)window;
        var button = window.GetVisualDescendants().OfType<Button>().Where(b => b.Classes.Contains("agent-model-choice") && b.IsEffectivelyVisible).ElementAt(row);
        _ = main.OpenAgentModelPickerAsync((TabViewModel)button.DataContext!, button);
        return CapturePicker(main);
    }

    private static Bitmap WithAgentMenu(Window window, Bitmap frame, TerminalView view)
    {
        view.OpenAgentMenu();
        return CapturePicker((MainWindow)window);
    }

    /// <summary>The picker Settings → AI assistance opens (#670), in its assistant mode.</summary>
    private static Bitmap WithAssistantPicker(SettingsWindow window)
    {
        _ = window.OpenAssistantPickerAsync();
        return CapturePicker(window);
    }

    private static Bitmap CapturePicker(Window window)
    {
        for (var i = 0; i < 5; i++)
        {
            Thread.Sleep(30);
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        var picker = window.OwnedWindows.OfType<AgentModelPickerWindow>().Single();
        picker.UpdateLayout();
        var result = picker.CaptureRenderedFrame() ?? throw new InvalidOperationException("The Agent and Model picker did not render");
        picker.Close(false);
        return result;
    }

    /// <summary>Opens the terminal view's Layout dropdown (#399) and draws it onto the window frame right-aligned below the Layout button.</summary>
    private static Bitmap WithLayoutMenu(Window window, Bitmap frame, TerminalView view)
    {
        var button = view.FindControl<Button>("LayoutButton") ?? throw new InvalidOperationException("The layout button is missing");
        var at = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window) ?? default;
        window.MouseDown(at, Avalonia.Input.MouseButton.Left);
        window.MouseUp(at, Avalonia.Input.MouseButton.Left);
        for (var i = 0; i < 5; i++)
        {
            Thread.Sleep(30);
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        var panel = view.FindControl<StackPanel>("LayoutMenuPanel") ?? throw new InvalidOperationException("The layout menu panel is missing");
        var menu = panel.GetVisualAncestors().OfType<Avalonia.Controls.FlyoutPresenter>().FirstOrDefault()
            ?? throw new InvalidOperationException("The layout menu did not open");
        menu.UpdateLayout();
        var (menuFrame, size) = PopupFrame(menu, frame);
        var corner = button.TranslatePoint(new Point(button.Bounds.Width, button.Bounds.Height), window) ?? default;
        var x = Math.Max(8, Math.Min(corner.X - size.Width, window.ClientSize.Width - size.Width - 8));
        var y = Math.Max(8, Math.Min(corner.Y + 2, window.ClientSize.Height - size.Height - 8));
        // Re-capture the window frame so the quiet Layout button's active (.open) frame and chevron are shown (#419).
        var openFrame = window.CaptureRenderedFrame() ?? frame;
        var result = new RenderTargetBitmap(openFrame.PixelSize, openFrame.Dpi);
        using (var ctx = result.CreateDrawingContext())
        {
            ctx.DrawImage(openFrame, new Rect(openFrame.Size));
            ctx.DrawImage(menuFrame, new Rect(0, 0, menuFrame.PixelSize.Width, menuFrame.PixelSize.Height), new Rect(new Point(x, y), size));
        }
        return result;
    }

    /// <summary>Opens a terminal header's ⋮ More actions menu (#433) by a click and draws it onto the window frame right-aligned below the button.</summary>
    private static Bitmap WithMoreMenu(Window window, Bitmap frame, Control header)
    {
        var button = header.FindControl<Button>("MoreButton") ?? throw new InvalidOperationException("The ⋮ button is missing");
        var at = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window) ?? default;
        window.MouseDown(at, Avalonia.Input.MouseButton.Left);
        window.MouseUp(at, Avalonia.Input.MouseButton.Left);
        for (var i = 0; i < 5; i++)
        {
            Thread.Sleep(30);
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        var item = header.FindControl<MenuItem>("ClearItem") ?? throw new InvalidOperationException("The Rensa menu item is missing");
        var menu = item.GetVisualAncestors().OfType<MenuFlyoutPresenter>().FirstOrDefault()
            ?? throw new InvalidOperationException("The ⋮ menu did not open");
        menu.UpdateLayout();
        var (menuFrame, size) = PopupFrame(menu, frame);
        var corner = button.TranslatePoint(new Point(button.Bounds.Width, button.Bounds.Height), window) ?? default;
        var x = Math.Max(8, Math.Min(corner.X - size.Width, window.ClientSize.Width - size.Width - 8));
        var y = Math.Max(8, Math.Min(corner.Y + 2, window.ClientSize.Height - size.Height - 8));
        var openFrame = window.CaptureRenderedFrame() ?? frame;
        var result = new RenderTargetBitmap(openFrame.PixelSize, openFrame.Dpi);
        using (var ctx = result.CreateDrawingContext())
        {
            ctx.DrawImage(openFrame, new Rect(openFrame.Size));
            ctx.DrawImage(menuFrame, new Rect(0, 0, menuFrame.PixelSize.Width, menuFrame.PixelSize.Height), new Rect(new Point(x, y), size));
        }
        return result;
    }

    /// <summary>Moves the main window's focused pane to a window of its own (#761) and captures that window.</summary>
    private static Bitmap WithDetachedWindow(MainWindow main, string? layoutId, string[] args)
    {
        var detached = main.DetachPane(main.TerminalViewControl.FocusedPaneIndex) ?? throw new InvalidOperationException("The pane could not be detached");
        // --fake-incoming-drop N[:empty] (#772): a pane of the main window dragged over pane N of this window, framed with what a drop does;
        // with :empty pane N is left empty, so the drop moves the pane there instead of swapping.
        var incoming = Value(args, "--fake-incoming-drop")?.Split(':');
        int? dropPane = incoming is [var dropAt, ..] && int.TryParse(dropAt, out var dropIndex) ? dropIndex : null;
        var keepEmpty = incoming is [_, "empty"] ? dropPane ?? -1 : -1;
        if (TerminalLayout.All.FirstOrDefault(l => l.Id == layoutId) is { } layout)
        {
            detached.SetLayout(layout.Id);
            foreach (var tab in main.TerminalPaneModels.Select(m => m?.Tab).OfType<TabViewModel>().ToList())
                if (Enumerable.Range(0, detached.Panes.Count).FirstOrDefault(i => detached.Panes[i] is null && i != keepEmpty, -1) is >= 0 and var free)
                    detached.SwitchPane(free, tab);
        }
        if (dropPane is { } over)
            detached.View.ShowIncomingDrop(over, main.TerminalPaneModels.FirstOrDefault(m => m is { IsUtility: false })?.Title ?? "");
        for (var i = 0; i < 6; i++)
        {
            Thread.Sleep(30);
            Dispatcher.UIThread.RunJobs();
            detached.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        var frame = detached.CaptureRenderedFrame() ?? throw new InvalidOperationException("The detached window did not render");
        return args.Contains("--fake-more-menu") ? WithMoreMenu(detached, frame, detached.View.FocusedPaneView!)
            : args.Contains("--fake-shortcuts") ? WithShortcuts(detached, frame, detached.View)
            : frame;
    }

    /// <summary>Opens the terminal view's keyboard shortcuts flyout (#405) and draws it onto the window frame right-aligned below the ? button.</summary>
    private static Bitmap WithShortcuts(Window window, Bitmap frame, TerminalView view)
    {
        var button = view.FindControl<Button>("ShortcutsButton") ?? throw new InvalidOperationException("The shortcuts button is missing");
        var at = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window) ?? default;
        window.MouseDown(at, Avalonia.Input.MouseButton.Left);
        window.MouseUp(at, Avalonia.Input.MouseButton.Left);
        for (var i = 0; i < 5; i++)
        {
            Thread.Sleep(30);
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        var panel = view.FindControl<StackPanel>("ShortcutsPanel") ?? throw new InvalidOperationException("The shortcuts panel is missing");
        var presenter = panel.GetVisualAncestors().OfType<Avalonia.Controls.FlyoutPresenter>().FirstOrDefault()
            ?? throw new InvalidOperationException("The shortcuts flyout did not open");
        presenter.UpdateLayout();
        var (flyoutFrame, size) = PopupFrame(presenter, frame);
        var corner = button.TranslatePoint(new Point(button.Bounds.Width, button.Bounds.Height), window) ?? default;
        var x = Math.Max(8, Math.Min(corner.X - size.Width, window.ClientSize.Width - size.Width - 8));
        var y = Math.Max(8, Math.Min(corner.Y + 2, window.ClientSize.Height - size.Height - 8));
        var result = new RenderTargetBitmap(frame.PixelSize, frame.Dpi);
        using (var ctx = result.CreateDrawingContext())
        {
            ctx.DrawImage(frame, new Rect(frame.Size));
            ctx.DrawImage(flyoutFrame, new Rect(0, 0, flyoutFrame.PixelSize.Width, flyoutFrame.PixelSize.Height), new Rect(new Point(x, y), size));
        }
        return result;
    }

    /// <summary>--fake-context question|confirm (#398): opens Rensa's question and draws it onto the frame, right-aligned below the group.</summary>
    private static Bitmap WithContextQuestion(Window window, Bitmap frame, TerminalView view, TerminalViewModel model)
    {
        view.AskContext(model, ContextCommand.ClearKind);
        for (var i = 0; i < 5; i++)
        {
            Thread.Sleep(30);
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        var pane = view.FocusedPaneView ?? throw new InvalidOperationException("The terminal view shows no pane");
        var group = pane.FindControl<Button>("MoreButton") ?? throw new InvalidOperationException("The ⋮ button is missing");
        var question = pane.FindControl<StackPanel>("ContextQuestion") ?? throw new InvalidOperationException("The context question is missing");
        var presenter = question.GetVisualAncestors().OfType<Avalonia.Controls.FlyoutPresenter>().FirstOrDefault()
            ?? throw new InvalidOperationException("The context question did not open");
        presenter.UpdateLayout();
        var (bitmap, size) = PopupFrame(presenter, frame);
        var corner = group.TranslatePoint(new Point(group.Bounds.Width, group.Bounds.Height), window) ?? default;
        var x = Math.Max(8, Math.Min(corner.X - size.Width, window.ClientSize.Width - size.Width - 8));
        var y = Math.Max(8, Math.Min(corner.Y + 2, window.ClientSize.Height - size.Height - 8));
        var result = new RenderTargetBitmap(frame.PixelSize, frame.Dpi);
        using (var ctx = result.CreateDrawingContext())
        {
            ctx.DrawImage(frame, new Rect(frame.Size));
            ctx.DrawImage(bitmap, new Rect(0, 0, bitmap.PixelSize.Width, bitmap.PixelSize.Height), new Rect(new Point(x, y), size));
        }
        return result;
    }

    /// <summary>Opens <paramref name="box"/> and draws its list onto the window frame below the box.</summary>
    private static Bitmap WithOpenList(Window window, Bitmap frame, ComboBox box, string what)
    {
        box.IsDropDownOpen = true;
        for (var i = 0; i < 3; i++)
        {
            Thread.Sleep(30);
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        var list = box.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Popup>().FirstOrDefault()?.Child
            ?? throw new InvalidOperationException($"The {what} did not open");
        list.UpdateLayout();
        // The list inherits the window's zoom (#326: the popup's InheritsTransform), which the popup root applies around it; render it
        // at that scale, as the real popup shows it, by rendering at a higher resolution and drawing it at the scaled size.
        var scale = (window as ZoomableWindow)?.ZoomScale ?? 1;
        var size = list.Bounds.Size * scale;
        if (size.Width <= 0) throw new InvalidOperationException($"The {what} did not open");
        var listFrame = new RenderTargetBitmap(new PixelSize((int)Math.Ceiling(size.Width * frame.Dpi.X / 96), (int)Math.Ceiling(size.Height * frame.Dpi.Y / 96)), frame.Dpi * scale);
        listFrame.Render(list);
        var cell = box.TranslatePoint(new Point(0, box.Bounds.Height), window) ?? default;
        var x = Math.Max(8, Math.Min(cell.X, window.ClientSize.Width - size.Width - 8));
        var y = Math.Max(8, Math.Min(cell.Y + 2, window.ClientSize.Height - size.Height - 8));
        var result = new RenderTargetBitmap(frame.PixelSize, frame.Dpi);
        using (var ctx = result.CreateDrawingContext())
        {
            ctx.DrawImage(frame, new Rect(frame.Size));
            // The source rectangle is in the bitmap's pixels, not its DIPs.
            ctx.DrawImage(listFrame, new Rect(0, 0, listFrame.PixelSize.Width, listFrame.PixelSize.Height), new Rect(new Point(x, y), size));
        }
        return result;
    }

    private static double? FakeChartHoverArg() => Environment.GetCommandLineArgs() is var args && args.Contains("--fake-chart-hover")
        ? double.TryParse(Value(args, "--fake-chart-hover"), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var f) ? f : 0.5
        : null;

    /// <summary>Shows one hover source per linked view and one for each standalone chart under <paramref name="root"/>.</summary>
    private static int HoverCharts(Visual root, double fraction)
    {
        var count = 0;
        var scopes = new HashSet<ChartTimeLink>();
        foreach (var chart in root.GetVisualDescendants().OfType<TimeHoverChart>().Where(c => c.IsEffectivelyVisible))
        {
            if (chart is UsageChart { ShowHover: false } || chart.TimeLink is { } scope && !scopes.Add(scope)) continue;
            if (chart is UsageChart usage) usage.SetHover(fraction);
            else if (chart is IndexedHoverChart indexed) indexed.SetHover(fraction);
            else continue;
            count++;
        }
        return count;
    }

    /// <summary>
    /// Opens <paramref name="tab"/>'s status popup and draws it onto the window frame below the status, as a
    /// hover would show it (a headless popup is its own surface, not part of the window's frame).
    /// </summary>
    /// <summary>--fake-peek-pinned: the popup a click on the status opens (a focused Flyout), rendered with its popup root so focus marks show (#290).</summary>
    private static Bitmap WithPinnedStatusPopup(MainWindow window, Bitmap frame, TabViewModel tab)
    {
        var target = window.GetVisualDescendants().OfType<StatusPeekButton>().First(b => b.DataContext == tab);
        window.OpenStatusPeekForScreenshot(target, tab);
        for (var i = 0; i < 5; i++)
        {
            Thread.Sleep(30);
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        var view = window.GetVisualDescendants().OfType<StatusPeekView>().FirstOrDefault()
            ?? (window.GetVisualRoot() as Visual)?.GetVisualDescendants().OfType<StatusPeekView>().FirstOrDefault()
            ?? throw new InvalidOperationException("The pinned status popup did not open");
        var root = (Visual?)view.GetVisualRoot() ?? throw new InvalidOperationException("The pinned status popup has no root");
        var size = ((Control)root).Bounds.Size;
        var popupFrame = new RenderTargetBitmap(new PixelSize((int)Math.Ceiling(size.Width), (int)Math.Ceiling(size.Height)), frame.Dpi);
        popupFrame.Render(root);
        Console.Error.WriteLine($"pinned popup root {root.GetType().Name} {size}, focused: {TopLevel.GetTopLevel(view)?.FocusManager?.GetFocusedElement()?.GetType().Name}");
        return popupFrame;
    }

    /// <summary>--fake-thumbnail (#429): the row's hover preview opened as the pointer opens it, drawn onto the frame below the row.</summary>
    private static Bitmap WithRowPreview(MainWindow window, Bitmap frame, TabViewModel tab)
    {
        var row = window.GetVisualDescendants().OfType<Border>().First(b => b.Classes.Contains("row") && b.DataContext == tab);
        if (!window.PreviewAllowed(row)) throw new InvalidOperationException("The row's preview would not open");
        var tip = (ToolTip)ToolTip.GetTip(row)!;
        ToolTip.SetIsOpen(row, true);
        for (var i = 0; i < 3; i++)
        {
            Thread.Sleep(30);
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        if (!tip.IsVisible || tip.Bounds.Width <= 0) throw new InvalidOperationException("The row's preview did not open");
        tip.Transitions = null;
        tip.Opacity = 1;
        tip.UpdateLayout();
        var (popupFrame, size) = PopupFrame(tip, frame);
        // Where a pointer over the row's name would open it: just below the pointer.
        var at = row.TranslatePoint(new Point(140, row.Bounds.Height - 6), window) ?? default;
        var x = Math.Max(8, Math.Min(at.X, window.ClientSize.Width - size.Width - 8));
        var y = Math.Max(8, Math.Min(at.Y, window.ClientSize.Height - size.Height - 8));
        var result = new RenderTargetBitmap(frame.PixelSize, frame.Dpi);
        using (var ctx = result.CreateDrawingContext())
        {
            ctx.DrawImage(frame, new Rect(frame.Size));
            ctx.DrawImage(popupFrame, new Rect(new Point(x, y), size));
        }
        return result;
    }

    private static Bitmap WithStatusPopup(Window window, Bitmap frame, TabViewModel tab)
    {
        // --fake-peek-usage (#509): the usage meters' preview instead of the status dot's.
        var part = Environment.GetCommandLineArgs().Contains("--fake-peek-usage") || FakeChartHoverArg() is not null ? PeekPart.Usage : PeekPart.Performance;
        var target = window.GetVisualDescendants().OfType<Control>()
            .First(c => c.DataContext == tab && c.IsEffectivelyVisible && ToolTip.GetTip(c) is ToolTip { Content: StatusPeekView peek } && peek.Part == part);
        var tip = (ToolTip)ToolTip.GetTip(target)!;
        // An exit with an error is shown as the click opens it, with ↻ as the primary action (#153).
        // So is a tab on credits with a reset left (#293), with its "Använd reset".
        if ((tab.IsExitError || tab.CanPeekUseReset) && part == PeekPart.Performance && tip.Content is StatusPeekView view) (view.ShowsActions, view.Part) = (true, PeekPart.All);
        return WithToolTip(window, frame, target, tip);
    }

    private static Bitmap WithToolTip(Window window, Bitmap frame, Control target, ToolTip tip)
    {
        ToolTip.SetIsOpen(target, true);
        for (var i = 0; i < 3; i++)
        {
            Thread.Sleep(30);
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        if (!tip.IsVisible || tip.Bounds.Width <= 0) throw new InvalidOperationException("The status popup did not open");
        // The tooltip fades in; a capture taken mid-fade would show the window through an opaque popup.
        tip.Transitions = null;
        tip.Opacity = 1;
        tip.UpdateLayout();
        // --fake-chart-hover F (#479): the popup's usage chart with its hover, as a pointer moved onto the popup shows it.
        if (FakeChartHoverArg() is { } hover && HoverCharts(tip, hover) > 0) Dispatcher.UIThread.RunJobs();
        var (popupFrame, size) = PopupFrame(tip, frame);
        var cell = target.TranslatePoint(new Point(0, target.Bounds.Height), window) ?? default;
        var x = Math.Max(8, Math.Min(cell.X, window.ClientSize.Width - size.Width - 8));
        var y = Math.Max(8, Math.Min(cell.Y + 6, window.ClientSize.Height - size.Height - 8));
        var result = new RenderTargetBitmap(frame.PixelSize, frame.Dpi);
        using (var ctx = result.CreateDrawingContext())
        {
            ctx.DrawImage(frame, new Rect(frame.Size));
            ctx.DrawImage(popupFrame, new Rect(new Point(x, y), size));
        }
        return result;
    }
}
