using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

[Collection(ConfigFileCollection.Name)]
public sealed class TokenStatisticsTests : IDisposable
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private readonly string _root = Directory.CreateTempSubdirectory("booster-token-stats-").FullName;
    private readonly string _language = Loc.Language;

    public TokenStatisticsTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private string Write(string relative, params string[] lines)
    {
        var file = Path.Combine(_root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        File.WriteAllLines(file, lines);
        return file;
    }

    private string Dir(string name) => Path.Combine(_root, name);
    private static DateTimeOffset At(int minutes) => Now.AddMinutes(minutes);
    private static object Counts(long input, long output) => new
    {
        input_tokens = input, output_tokens = output, total_tokens = input + output,
        cached_input_tokens = input / 2, reasoning_output_tokens = output / 2,
    };
    private static string Event(string type, int minutes, object payload) => JsonSerializer.Serialize(new { type, timestamp = At(minutes), payload });
    private static string Meta(string id, string cwd) => Event("session_meta", -120, new { id, cwd, timestamp = At(-120) });
    private static string Context(string model, string cwd, int minutes) => Event("turn_context", minutes, new { model, cwd });
    private static string Legacy(int minutes, long totalInput, long totalOutput, long lastInput, long lastOutput) =>
        Event("event_msg", minutes, new { type = "token_count", info = new
        {
            total_token_usage = Counts(totalInput, totalOutput), last_token_usage = Counts(lastInput, lastOutput),
        } });
    private static string Modern(string id, string thread, string model, int minutes, long input, long output) =>
        Event("token_usage_record", minutes, new { response_id = id, thread_id = thread, model, usage = Counts(input, output) });
    private static string Message(string id, string cwd, int minutes, long output) => JsonSerializer.Serialize(new
    {
        type = "assistant", timestamp = At(minutes), cwd,
        message = new { id, model = "claude-sonnet-sample", usage = new
        {
            input_tokens = 20, cache_creation_input_tokens = 80, cache_read_input_tokens = 400, output_tokens = output,
            cache_creation = new { ephemeral_5m_input_tokens = 80 }, output_tokens_details = new { thinking_tokens = 3 },
        }, content = "PRIVATE TEST CONTENT" },
    });

    [Fact]
    public void RequestEncodingPreservesTheProtocolPathsAndAccountIsolationFilters()
    {
        var paths = new[] { "/srv/Atlas \"quoted\"", "/srv/Ångström" };
        var others = new[] { "", "~/.codex-other", "/srv/team \"studio\"", "relative", "/invalid;path", "/invalid\npath" };
        var encoded = TokenStatistics.SerializeRequest("codex", "~/.codex-studio", others, paths, Now);
        using var document = JsonDocument.Parse(encoded);
        var request = document.RootElement;
        Assert.Equal(6, request.EnumerateObject().Count());
        Assert.Equal("codex", request.GetProperty("agent").GetString());
        Assert.Equal("~/.codex-studio", request.GetProperty("directory").GetString());
        Assert.Equal(others.Take(3), request.GetProperty("otherDirectories").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal(paths, request.GetProperty("tabPaths").EnumerateArray().Select(p => p.GetString()));
        Assert.Equal((Now - TokenStatistics.Keep).ToUnixTimeMilliseconds(), request.GetProperty("since").GetInt64());
        Assert.Equal(Now.ToUnixTimeMilliseconds(), request.GetProperty("until").GetInt64());
        using var recent = JsonDocument.Parse(TokenStatistics.SerializeRequest("codex", "", [], [], Now, Now.AddHours(-2)));
        Assert.Equal(Now.AddHours(-2).ToUnixTimeMilliseconds(), recent.RootElement.GetProperty("since").GetInt64());
    }

    /// <summary>#753: a log last written before `since` is not opened, so old history cannot make a recent report partial.</summary>
    [LinuxFact]
    public void LogsOlderThanSinceAreNotOpenedAndDoNotMakeTheReportPartial()
    {
        // 17 sparse 12 MiB logs: more than the reader's 192 MiB budget, last written before the requested time.
        for (var i = 0; i < 17; i++)
        {
            var path = Write($"claude/projects/atlas/old-{i:D2}.jsonl");
            using (var stream = new FileStream(path, FileMode.Open)) stream.SetLength(12 * 1024 * 1024);
            File.SetLastWriteTimeUtc(path, Now.AddHours(-3).UtcDateTime);
        }
        var recent = Write("claude/projects/atlas/recent.jsonl", Message("msg_a", Dir("atlas"), -30, 5));
        File.SetLastWriteTimeUtc(recent, Now.AddMinutes(-30).UtcDateTime);
        var report = TokenStatistics.Read("", "claude", Dir("claude"), [], [], Now, Now.AddHours(-2));
        Assert.Equal(TokenReportState.Available, report.State);
        Assert.Equal(505, Assert.Single(report.Readings).Total);
        Assert.Equal(TokenReportState.Partial, TokenStatistics.Read("", "claude", Dir("claude"), [], [], Now).State);
    }

    [LinuxFact]
    public void ARecentSinceKeepsTheCodexBaselineAndLeavesOutAResponseThatBeganEarlier()
    {
        var cwd = Dir("boreal");
        Write("codex/sessions/rollout-legacy.jsonl", Meta("legacy", cwd), Context("gpt-older", cwd, -110),
            Legacy(-100, 100, 25, 100, 25), Legacy(-30, 200, 50, 100, 25));
        var codex = TokenStatistics.Read("", "codex", Dir("codex"), [], [], Now, Now.AddHours(-1));
        Assert.Equal(TokenReportState.Available, codex.State);
        Assert.Equal(125, Assert.Single(codex.Readings).Total);

        Write("claude/projects/atlas/thread.jsonl", Message("msg_a", Dir("atlas"), -90, 5), Message("msg_a", Dir("atlas"), -30, 10),
            Message("msg_b", Dir("atlas"), -20, 30));
        var claude = TokenStatistics.Read("", "claude", Dir("claude"), [], [], Now, Now.AddHours(-1));
        Assert.Equal(530, Assert.Single(claude.Readings).Total);
    }

    [LinuxFact]
    public void TheReaderRequestWorksWhenJsonReflectionIsDisabledByPublishing()
    {
        WriteTrimSafeHistory("trim-safe/sessions/rollout-sample.jsonl", "/srv/sample");
        var report = TokenStatistics.Read("", "codex", Dir("trim-safe"), [], [], Now);
        Assert.Equal(TokenReportState.Available, report.State);
        Assert.Equal(250, report.Readings.Sum(r => r.Total));
        Assert.Equal(2, report.Readings.Count);
    }

    private void WriteTrimSafeHistory(string relative, string cwd)
    {
        // These fixtures also run in an isolated runtime with JSON reflection disabled, like the release.
        var at = At(-10).ToString("O", System.Globalization.CultureInfo.InvariantCulture);
        Write(relative,
            """{"type":"session_meta","timestamp":"$at$","payload":{"id":"sample-thread","cwd":"$cwd$","timestamp":"$at$"}}"""
                .Replace("$at$", at).Replace("$cwd$", JsonEncodedText.Encode(cwd).ToString()),
            """{"type":"token_usage_record","timestamp":"$at$","payload":{"response_id":"sample-a","thread_id":"sample-thread","model":"gpt-atlas","usage":{"input_tokens":120,"output_tokens":40}}}""".Replace("$at$", at),
            """{"type":"token_usage_record","timestamp":"$at$","payload":{"response_id":"sample-b","thread_id":"sample-thread","model":"gpt-boreal","usage":{"input_tokens":60,"output_tokens":30}}}""".Replace("$at$", at));
    }

    [WslPaneFact]
    public void WindowsReadsSyntheticCodexHistoryFromTheConfiguredWslDistribution()
    {
        var cwd = PathMapping.ToWslPath(Dir("atlas"));
        WriteTrimSafeHistory("codex/sessions/2026/12/10/rollout-wsl.jsonl", cwd);
        var report = TokenStatistics.Read(Environment.GetEnvironmentVariable("BOOSTERAI_TEST_WSL_DISTRO") ?? "Ubuntu",
            "codex", PathMapping.ToWslPath(Dir("codex")), [], [new("Atlas", cwd)], Now);
        Assert.Equal(TokenReportState.Available, report.State);
        Assert.Equal(250, report.Readings.Sum(r => r.Total));
        Assert.Equal(2, report.Readings.Select(r => r.Model).Distinct().Count());
        Assert.All(report.Readings, row => Assert.Equal(0, row.Tab));
    }

    [LinuxFact]
    public void ClaudeCountsEachResponseOnceAndAddsSeparateCacheComponents()
    {
        Write("claude/projects/project/thread.jsonl", Message("msg_a", Dir("atlas"), -30, 5), Message("msg_a", Dir("atlas"), -29, 10),
            Message("msg_old", Dir("atlas"), -16 * 24 * 60, 10), Message("msg_b", Dir("boreal"), -10, 30));
        Write("claude/projects/project/thread/subagents/agent-sample.jsonl", Message("msg_b", Dir("boreal"), -10, 30), Message("msg_c", Dir("external"), -5, 15));
        Write("archive/projects/project/thread.jsonl", Message("msg_elsewhere", Dir("atlas"), -5, 999));
        File.CreateSymbolicLink(Dir("claude/projects/project/symlink.jsonl"), Dir("archive/projects/project/thread.jsonl"));
        var report = TokenStatistics.Read("", "claude", Dir("claude"), [Dir("archive")],
            [new("Atlas", Dir("atlas")), new("Boreal", Dir("boreal")), new("Boreal subtab", Dir("boreal"))], Now);

        Assert.Equal(TokenReportState.Available, report.State);
        Assert.Equal(3, report.Readings.Count);
        Assert.Equal(1555L, report.Readings.Sum(r => r.Total));
        var atlas = Assert.Single(report.Readings, r => r.Tab == 0);
        Assert.Equal(510, atlas.Total);
        Assert.Equal(2, report.Readings.Count(r => r.Tab is null));
        Assert.All(report.Readings, row => Assert.Equal("claude-sonnet-sample", row.Model));
    }

    [LinuxFact]
    public void CodexUsesResponseModelAndDeltasWithoutCountingCacheOrQuotaEventsTwice()
    {
        var cwd = Dir("boreal");
        Write("codex/sessions/2026/12/10/rollout-modern.jsonl", Meta("modern", cwd), Context("configured-fallback", cwd, -80),
            Legacy(-79, 45, 5, 45, 5), Modern("response_a", "modern", "gpt-measured", -75, 120, 40), Legacy(-75, 165, 45, 120, 40),
            Legacy(-74, 165, 45, 120, 40), Modern("response_b", "modern", "gpt-tools", -70, 60, 30),
            Modern("copied", "parent", "gpt-unrelated", -68, 1000, 1000));
        Write("codex/archived_sessions/rollout-copy.jsonl", Meta("modern", cwd),
            Modern("response_a", "modern", "gpt-measured", -75, 120, 40), Modern("response_b", "modern", "gpt-tools", -70, 60, 30));
        Write("codex/sessions/2026/12/09/rollout-legacy.jsonl", Meta("legacy", cwd), Context("gpt-older", cwd, -88),
            Legacy(-85, 100, 25, 100, 25), Legacy(-84, 100, 25, 100, 25),
            Context("gpt-newer", cwd, -83), Legacy(-81, 200, 50, 100, 25));
        var report = TokenStatistics.Read("", "codex", Dir("codex"), [], [new("Boreal", cwd)], Now);

        Assert.Equal(TokenReportState.Available, report.State);
        Assert.Equal(5, report.Readings.Count);
        Assert.Equal(550L, report.Readings.Sum(r => r.Total));
        Assert.Contains(report.Readings, r => r is { Model: "gpt-measured", Total: 160, Tab: 0 });
        Assert.Contains(report.Readings, r => r is { Model: "gpt-tools", Total: 90, Tab: 0 });
        Assert.Contains(report.Readings, r => r is { Model: "gpt-older", Total: 125 });
        Assert.Contains(report.Readings, r => r is { Model: "gpt-newer", Total: 125 });
    }

    [LinuxFact]
    public void SharedLogRootsDoNotReportTheSameUsageUnderMultipleAccounts()
    {
        Write("claude/projects/project/thread.jsonl", Message("msg_a", Dir("atlas"), -5, 10));
        Directory.CreateDirectory(Dir("other"));
        Directory.CreateSymbolicLink(Dir("other/projects"), Dir("claude/projects"));
        Assert.Equal(TokenReportState.Shared, TokenStatistics.Read("", "claude", Dir("claude"), [Dir("other")], [], Now).State);
        Assert.Empty(TokenStatistics.Read("", "claude", Dir("other"), [Dir("claude")], [], Now).Readings);
    }

    [LinuxFact]
    public void TruncatedHistoryIsPartialAndSkipsTheFirstLegacyCounterWithoutABaseline()
    {
        var cwd = Dir("boreal");
        var filler = new string('x', 1024 * 1024 + 30);
        Write("codex/sessions/rollout-big.jsonl", [Meta("big", cwd), .. Enumerable.Repeat(filler, 13),
            Context("gpt-late", cwd, -5), Legacy(-4, 800, 200, 80, 20), Legacy(-3, 900, 220, 100, 20)]);
        var report = TokenStatistics.Read("", "codex", Dir("codex"), [], [new("Boreal", cwd)], Now);
        Assert.Equal(TokenReportState.Partial, report.State);
        Assert.Equal(120, Assert.Single(report.Readings).Total);
    }

    [LinuxFact]
    public void AnUnreadableLogRootIsNotReportedAsAnEmptyHistory()
    {
        Write("blocked/projects", "not a directory");
        var report = TokenStatistics.Read("", "claude", Dir("blocked"), [], [], Now);
        Assert.Equal(TokenReportState.Unavailable, report.State);
        Assert.Empty(report.Readings);
        var missing = TokenStatistics.Read("", "claude", Dir("missing"), [], [], Now);
        Assert.Equal(TokenReportState.Available, missing.State);
        Assert.Empty(missing.Readings);
        Write("mixed/sessions", "not a directory");
        Write("mixed/archived_sessions/rollout-readable.jsonl", Meta("readable", Dir("atlas")),
            Modern("response", "readable", "gpt-atlas", -10, 120, 40));
        var partial = TokenStatistics.Read("", "codex", Dir("mixed"), [], [], Now);
        Assert.Equal(TokenReportState.Partial, partial.State);
        Assert.Equal(160, Assert.Single(partial.Readings).Total);
    }

    [LinuxFact]
    public void AFileDiscoveryCapLeavesAnExplicitPartialReport()
    {
        for (var i = 0; i < 402; i++) Write($"claude/projects/atlas/{i:D3}.jsonl");
        var report = TokenStatistics.Read("", "claude", Dir("claude"), [], [], Now);
        Assert.Equal(TokenReportState.Partial, report.State);
        Assert.Empty(report.Readings);
    }

    [Fact]
    public void TheHistogramAndBothBreakdownsUseTheSamePeriodAndFilters()
    {
        Loc.Use("en");
        using var vm = new MainViewModel(new AppConfig());
        var card = new ModelGaugeBox("codex", "", "", []);
        var model = new AccountStatisticsViewModel(vm, card, "Standard", [new("Atlas", "/atlas"), new("Boreal", "/boreal")], null);
        model.SetReport(new(TokenReportState.Available, [new(At(-23 * 60), "orion", 0, 120, 15), new(At(-90), "lyra", 1, 150, 100),
            new(At(-30), "lyra", null, 50, 10), new(At(-60), null, null, 30, 20), new(At(-8 * 24 * 60), "orion", 0, 700, 10)]), Now);

        Assert.Equal(495, model.Bars.Sum(b => b.Tokens));
        Assert.Equal(350, model.Bars.Sum(b => b.Input));
        Assert.Equal(145, model.Bars.Sum(b => b.Output));
        Assert.Contains(model.Bars, bar => bar.Input is null && bar.Output is null);
        Assert.Equal(495, model.ModelBreakdown.Sum(b => b.Tokens));
        Assert.Equal(495, model.TabBreakdown.Sum(b => b.Tokens));
        Assert.Contains("lyra", model.Insight);
        model.SelectedPeriod = model.Periods.Single(p => p.Days == 14);
        Assert.Equal(1205, model.Bars.Sum(b => b.Tokens));
        Assert.Contains("orion", model.Insight);
        model.SelectedPeriod = model.Periods.Single(p => p.Days == 1);
        model.SelectedModel = model.Models.Single(m => m.Value == "lyra");
        model.SelectedTab = model.Tabs.Single(t => t.Value == -1);
        model.SelectedMetric = model.Metrics.Single(m => m.Metric == TokenMetric.Output);
        Assert.Equal(10, model.Bars.Sum(b => b.Tokens));
        Assert.All(model.Bars, bar => Assert.Null(bar.Input));
        Assert.Equal(10, Assert.Single(model.Bars, b => b.Output.HasValue).Output);
        Assert.Equal(24, model.Bars.Count);
        Assert.Equal("No unique tab match", Assert.Single(model.TabBreakdown).Label);
        Assert.Equal("lyra", Assert.Single(model.ModelBreakdown).Label);
        Assert.False(model.HasInsight);
        model.SelectedTab = model.Tabs.Single(t => t.Value == 0);
        Assert.True(model.HasEmpty);
        Assert.False(model.HasTokens);
        Assert.Empty(model.Total);
    }

    [LinuxFact]
    public void TheAgentBoxLoadsItsAccountAcrossAllLoggedModelsInsteadOfTheCurrentTabModel()
    {
        var cwd = Dir("atlas");
        Write("studio/sessions/2026/12/10/rollout-sample.jsonl", Meta("studio", cwd),
            Modern("response_a", "studio", "gpt-atlas", -20, 120, 40),
            Modern("response_b", "studio", "gpt-boreal", -10, 60, 30));
        Write("other/sessions/2026/12/10/rollout-other.jsonl", Meta("other", cwd),
            Modern("other_response", "other", "gpt-private", -10, 900, 100));
        UiSession.Run(() =>
        {
            Loc.Use("en");
            using var vm = new MainViewModel(new AppConfig
            {
                ShowModelGauges = true,
                Accounts = [new AgentAccount { Agent = "codex", Name = "Studio", Id = "studio", Directory = Dir("studio") },
                    new AgentAccount { Agent = "codex", Name = "Other", Id = "other", Directory = Dir("other") }],
                Tabs = [new TabConfig { Name = "Atlas", Llm = "codex", Account = "studio", Directory = cwd, Model = "current-tab-model" }],
            }) { LimitsClock = () => Now };
            vm.ShowSampleLimitsForAll();
            vm.RefreshModelGauges();
            var requests = 0;
            vm.ReadTokenStatistics = (distro, agent, directory, others, tabs, now, _) =>
            {
                requests++;
                Assert.Equal("codex", agent);
                Assert.Equal(Dir("studio"), directory);
                Assert.Contains(Dir("other"), others);
                return Task.FromResult(TokenStatistics.Read(distro, agent, directory, others, tabs, now));
            };
            var window = new MainWindow(vm) { Width = 1200, Height = 820 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                var card = window.GetVisualDescendants().OfType<Button>().Single(b => b.DataContext is ModelGaugeBox { Account: "Studio" });
                card.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                var page = window.GetVisualDescendants().OfType<AccountStatisticsView>().Single();
                var model = Assert.IsType<AccountStatisticsViewModel>(page.DataContext);
                Assert.True(page.IsVisible);
                Assert.Equal(1, requests);
                Assert.Null(model.SelectedModel.Value);
                Assert.Equal(250, model.Bars.Sum(b => b.Tokens));
                Assert.Equal(new[] { "gpt-atlas", "gpt-boreal" }, model.ModelBreakdown.Select(b => b.Label).Order().ToArray());
                Assert.Equal("Atlas", Assert.Single(model.TabBreakdown).Label);
                Assert.DoesNotContain(model.Models, m => m.Value == "current-tab-model" || m.Value == "gpt-private");
                model.SelectedModel = model.Models.Single(m => m.Value == "gpt-atlas");
                Assert.Equal(160, model.Bars.Sum(b => b.Tokens));
                model.SelectedModel = model.Models[0];
                Assert.Equal(250, model.Bars.Sum(b => b.Tokens));
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public async Task RefreshDistinguishesLoadingEmptyAndUnreadableHistory()
    {
        Loc.Use("en");
        using var owner = new MainViewModel(new AppConfig());
        var pending = new TaskCompletionSource<TokenReport>();
        var model = new AccountStatisticsViewModel(owner, new ModelGaugeBox("codex", "", "", []), "Standard", [], _ => pending.Task);
        var refresh = model.RefreshAsync();
        Assert.True(model.IsLoading);
        Assert.False(model.CanRefresh);
        Assert.False(model.HasEmpty);
        pending.SetResult(TokenReport.Without(TokenReportState.Available));
        await refresh;
        Assert.False(model.IsLoading);
        Assert.True(model.HasEmpty);
        Assert.False(model.HasDataNote);
        pending = new();
        refresh = model.RefreshAsync();
        pending.SetResult(TokenReport.Without(TokenReportState.Unavailable));
        await refresh;
        Assert.False(model.HasEmpty);
        Assert.True(model.HasDataNote);
        Assert.Contains("Could not read", model.DataNote);
    }

    [Fact]
    public void AccountChartStartsAsLinesAndTheKeyboardCanSwitchModesWithoutChangingFiltersOrLinkedTime() => UiSession.Run(() =>
    {
        Loc.Use("en");
        var now = new DateTimeOffset(DateTime.Today.AddHours(12));
        DateTimeOffset AtMinute(int minutes) => now.AddMinutes(minutes);
        using var vm = new MainViewModel(new AppConfig
        {
            Tabs = [new TabConfig { Name = "Atlas", Llm = "codex", Directory = "/atlas", Model = "gpt-atlas" }],
        }) { LimitsClock = () => now };
        var card = new ModelGaugeBox("codex", "", "", []);
        var report = new TokenReport(TokenReportState.Available,
            [new(AtMinute(-210), "gpt-atlas", 0, 30, 4), new(AtMinute(-50), "gpt-atlas", 0, 40, 7), new(AtMinute(-10), "gpt-other", null, 100, 20)]);
        vm.UsageHistory.Set("codex", "", new UsageSeries
        {
            Samples = [new(T: AtMinute(-90).ToUnixTimeSeconds(), S: 15, W: 35), new(T: AtMinute(-20).ToUnixTimeSeconds(), S: 20, W: 40)],
        });
        var window = new MainWindow(vm) { Width = 1200, Height = 920 };
        window.Show();
        try
        {
            var model = window.OpenAccountStatistics(card, sample: true);
            model.SetReport(report, now);
            Dispatcher.UIThread.RunJobs();
            var view = window.AccountStatisticsPage;
            var chart = view.FindControl<TokenHistogram>("Histogram")!;
            var lines = view.FindControl<RadioButton>("TokenLinesMode")!;
            var bars = view.FindControl<RadioButton>("TokenBarsMode")!;
            var quota = view.GetVisualDescendants().OfType<UsageChart>().Single();

            void ChooseWithKeyboard(RadioButton option)
            {
                Assert.True(option.IsEffectivelyVisible);
                Assert.True(option.Focus(NavigationMethod.Tab));
                window.KeyPress(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
                window.KeyRelease(Key.Space, RawInputModifiers.None, PhysicalKey.Space, null);
                Dispatcher.UIThread.RunJobs();
                Assert.True(option.IsChecked);
                Assert.Same(option, window.FocusManager?.GetFocusedElement());
            }

            Assert.Equal("Lines", lines.Content);
            Assert.Equal("Bars", bars.Content);
            Assert.True(lines.IsChecked);
            Assert.False(bars.IsChecked ?? false);
            Assert.True(chart.ShowLines);
            Assert.Contains(chart.Bars, b => b.Input.HasValue && b.Output.HasValue);
            chart.SetHover(1);
            Assert.Contains("Input", chart.HoverText);
            Assert.Contains("Output", chart.HoverText);
            Assert.Contains("All tokens", chart.HoverText);

            ChooseWithKeyboard(bars);
            Assert.False(chart.ShowLines);
            Assert.False(lines.IsChecked);
            model.SelectedPeriod = model.Periods.Single(p => p.Days == 1);
            model.SelectedModel = model.Models.Single(m => m.Value == "gpt-atlas");
            model.SelectedTab = model.Tabs.Single(t => t.Value == 0);
            model.SelectedMetric = model.Metrics.Single(m => m.Metric == TokenMetric.Output);
            Dispatcher.UIThread.RunJobs();
            Assert.True(bars.IsChecked);
            Assert.False(chart.ShowLines);
            Assert.Same(model.Bars, chart.Bars);
            Assert.Equal(24, chart.Bars.Count);
            Assert.All(chart.Bars, b => Assert.Null(b.Input));
            Assert.Equal(11, chart.Bars.Sum(b => b.Output));
            Assert.Contains(chart.Bars, b => !b.HasReading);

            quota.SetHover(23.5 / 24);
            Assert.Equal(23, chart.LinkedBucket);
            Assert.Empty(chart.HoverText);
            ChooseWithKeyboard(lines);
            Assert.True(chart.ShowLines);
            Assert.Equal(23, chart.LinkedBucket);
            Assert.Empty(chart.HoverText);
            Assert.Equal(TokenMetric.Output, model.SelectedMetric.Metric);
            Assert.Equal("gpt-atlas", model.SelectedModel.Value);
            Assert.Equal(0, model.SelectedTab.Value);

            ChooseWithKeyboard(bars);
            window.CloseAccountStatistics();
            window.OpenAccountStatistics(card, sample: true).SetReport(report, now);
            Dispatcher.UIThread.RunJobs();
            Assert.True(lines.IsChecked);
            Assert.True(chart.ShowLines);

            window.OpenUsageDetail(vm.Tabs[0], sample: true);
            window.UsageDetailModel!.ShowSampleTokens();
            Dispatcher.UIThread.RunJobs();
            var detail = window.GetVisualDescendants().OfType<UsageDetailView>().Single();
            var tabChart = detail.FindControl<TokenHistogram>("TokenChart")!;
            Assert.True(tabChart.IsEffectivelyVisible);
            Assert.False(tabChart.ShowLines);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void AccountQuotaHistoryHasItsOwnSectionEvenWithoutTokenStatistics() => UiSession.Run(() =>
    {
        Loc.Use("en");
        using var vm = new MainViewModel(new AppConfig { Tabs = [] }) { LimitsClock = () => Now };
        var window = new MainWindow(vm) { Width = 1200, Height = 820 };
        window.Show();
        try
        {
            var model = window.OpenAccountStatistics(new ModelGaugeBox("agy", "", "", []), sample: true);
            model.SetReport(TokenReport.Without(TokenReportState.Unsupported), Now);
            Dispatcher.UIThread.RunJobs();
            var page = window.GetVisualDescendants().OfType<AccountStatisticsView>().Single();
            var section = page.FindControl<Border>("AccountQuotaSection")!;
            var empty = page.FindControl<TextBlock>("AccountQuotaEmpty")!;
            var chart = section.GetVisualDescendants().OfType<QuotaHistoryChart>().Single();
            Assert.False(model.HasTokenSource);
            Assert.True(section.IsVisible);
            Assert.True(empty.IsVisible);
            Assert.False(chart.IsVisible);

            vm.UsageHistory.Set("agy", "", new UsageSeries
            {
                Samples = [new(T: Now.AddHours(-2).ToUnixTimeSeconds(), S: 15, W: 35),
                    new(T: Now.AddHours(-1).ToUnixTimeSeconds(), S: 20, W: 40)],
            });
            model.SelectedPeriod = model.Periods.Single(p => p.Days == 1);
            Dispatcher.UIThread.RunJobs();
            Assert.True(section.IsVisible);
            Assert.False(empty.IsVisible);
            Assert.True(chart.IsVisible);
            Assert.Equal(TimeSpan.FromDays(1), chart.Data!.Span);
            Assert.Equal(2, chart.Data.Lines.Count);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void CardsOpenForTheSelectedAccountWithNoTabsAndEscapeRestoresKeyboardFocus()
    {
        UiSession.Run(() =>
        {
            Loc.Use("sv");
            using var vm = new MainViewModel(new AppConfig
            {
                ShowModelGauges = true,
                Accounts = [new AgentAccount { Agent = "codex", Name = "Studio", Id = "studio", Directory = "~/.codex-studio" }],
            });
            vm.ShowSampleLimitsForAll();
            vm.RefreshModelGauges();
            var requests = new List<(string Agent, string Directory, int Tabs)>();
            vm.ReadTokenStatistics = (_, agent, directory, _, tabs, _, _) =>
            {
                requests.Add((agent, directory, tabs.Count));
                return Task.FromResult(TokenReport.Without(TokenReportState.Available));
            };
            var window = new MainWindow(vm) { Width = 1200, Height = 820 };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                var card = window.GetVisualDescendants().OfType<Button>().Single(b => b.DataContext is ModelGaugeBox { Account: "Studio" });
                card.Focus(NavigationMethod.Tab);
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                Dispatcher.UIThread.RunJobs();
                var view = window.GetVisualDescendants().OfType<AccountStatisticsView>().Single();
                Assert.True(view.IsVisible);
                var model = Assert.IsType<AccountStatisticsViewModel>(view.DataContext);
                Assert.Equal("Studio", model.Account);
                Assert.Equal(("codex", "~/.codex-studio", 0), Assert.Single(requests));
                Assert.Equal("BackButton", (window.FocusManager?.GetFocusedElement() as Button)?.Name);
                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                Dispatcher.UIThread.RunJobs();
                Assert.False(view.IsVisible);
                Assert.Same(card, window.FocusManager?.GetFocusedElement());
            }
            finally { window.Close(); }
        });
    }
}
