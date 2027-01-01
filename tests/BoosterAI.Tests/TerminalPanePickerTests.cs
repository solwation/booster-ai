using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using IconPath = Avalonia.Controls.Shapes.Path;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// Multi-pane terminal tab picker (#416): active tabs, "Empty pane" option to clear a pane,
/// a non-selectable divider, and inactive tabs in muted styling that tick, start and open in the chosen pane.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TerminalPanePickerTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-pane-picker").FullName;
    private readonly string _language = Loc.Language;

    public TerminalPanePickerTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private static MainViewModel CreateVm()
    {
        var vm = new MainViewModel(new AppConfig
        {
            TerminalLayout = "split-h",
            Tabs =
            [
                new() { Id = "t-atlas", Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Enabled = true },
                new() { Id = "t-boreal", Name = "Boreal", Directory = "/srv/boreal", Llm = "codex", Enabled = true },
                new() { Id = "t-cirrus", Name = "Cirrus", Directory = "/srv/cirrus", Llm = "agy", Enabled = false },
            ],
        });
        // First two are running; Cirrus is inactive (unticked, never started).
        foreach (var tab in vm.Tabs.Take(2))
        {
            tab.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab" + tab.Name);
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.SetState(TabState.Running, null, activity: Activity.Idle);
        }
        return vm;
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OpenPickerShowsDistinctIconsOnlyForSpecialChoices(bool single) => UiSession.Run(() =>
    {
        var vm = CreateVm();
        vm.TerminalLayout = single ? TerminalLayout.SingleId : TerminalLayout.Grid2x2Id;
        var window = new MainWindow(vm) { Width = 1600, Height = 960 };
        window.TerminalViewControl.IssueflowEnabled = true;
        window.Show();
        try
        {
            window.OpenTerminalView(vm.Tabs[0]);
            Dispatcher.UIThread.RunJobs();
            var picker = window.TerminalViewControl.PaneViews[0].FindControl<ComboBox>("TabSwitch")!;
            picker.IsDropDownOpen = true;
            Dispatcher.UIThread.RunJobs();

            static IEnumerable<IconPath> Icons(Control parent) => parent.GetVisualDescendants()
                .OfType<IconPath>().Where(p => p.Classes.Contains("pane-choice") && p.IsEffectivelyVisible);

            var items = picker.GetRealizedContainers().OfType<ComboBoxItem>().ToList();
            Assert.Equal(picker.ItemCount, items.Count);
            var symbols = new HashSet<Rect>();
            IconPath? statistics = null;
            foreach (var item in items)
            {
                var choice = Assert.IsType<PaneTabChoice>(item.Content);
                if (!choice.IsSpecial)
                {
                    Assert.Empty(Icons(item));
                    continue;
                }

                if (choice.IsIssueflow)
                {
                    Assert.False(single);
                    Assert.Empty(Icons(item));
                    var logo = Assert.Single(item.GetVisualDescendants().OfType<Border>(),
                        b => b.Classes.Contains("issueflow-icon") && b.IsEffectivelyVisible);
                    Assert.NotNull(logo.Background);
                    Assert.NotNull(Assert.IsType<IconPath>(logo.Child).Data);
                    continue;
                }

                var icon = Assert.Single(Icons(item));
                Assert.Equal(new Size(16, 16), icon.Bounds.Size);
                Assert.NotNull(icon.Stroke);
                Assert.NotNull(icon.Data);
                Assert.True(symbols.Add(icon.Data.Bounds));
                Assert.Contains(item.GetVisualDescendants().OfType<TextBlock>(),
                    t => t.IsEffectivelyVisible && t.Text == choice.Name);
                if (choice.IsStatistics) statistics = icon;
            }
            Assert.Equal(single ? 1 : 4, symbols.Count);
            if (single) return;

            // Clicking the symbol must select the row and leave the compact header text-only.
            Assert.NotNull(statistics);
            var root = TopLevel.GetTopLevel(statistics)!;
            var point = statistics.TranslatePoint(new Point(8, 8), root)!.Value;
            root.MouseMove(point);
            root.MouseDown(point, Avalonia.Input.MouseButton.Left);
            root.MouseUp(point, Avalonia.Input.MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.TerminalPaneModels[0]?.IsStatistics);
            Assert.False(picker.IsDropDownOpen);
            Assert.Empty(Icons(picker));
        }
        finally { window.Close(); }
    });

    [Fact]
    public void MaintenanceShellRetryKeepsCapturedDistributionAfterSettingsChange()
    {
        UiSession.Run(() =>
        {
            var cfg = new AppConfig { Tabs = [new() { Name = "Atlas" }] };
            var vm = new MainViewModel(cfg);
            var row = vm.Tabs[0];
            row.Track = new TabTrack("/s/lib.sh", "/s", "tab1");
            row.SetState(TabState.Running, null);
            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(row);
                window.ShowPaneShell(0, PaneShell.WSL, sample: true);
                vm.MaintenanceRestart.Offer("Ubuntu");
                vm.MaintenanceRestart.Persist();
                cfg.WslDistro = "Debian";
                var targets = new List<string>();
                window.MaintenanceReopenShell = (shell, distro) =>
                {
                    targets.Add(distro);
                    var result = TerminalViewModel.ForShell(shell, distro, sample: true);
                    if (targets.Count == 1) result.ShellStartError = "synthetic failure";
                    return result;
                };
                Assert.NotEmpty(vm.MaintenanceRestart.RestoreShells());
                cfg.WslDistro = "Fedora";
                Assert.Empty(vm.MaintenanceRestart.RestoreShells());
                Assert.Equal(new[] { "Ubuntu", "Ubuntu" }, targets);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void MaintenanceRetriesOnlyFailedShellPaneAndPreservesNativeFocus()
    {
        UiSession.Run(() =>
        {
            var vm = CreateVm();
            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                window.SetTerminalLayout(TerminalLayout.Grid2x2Id);
                window.ShowPaneShell(0, PaneShell.WSL, sample: true);
                window.ShowPaneShell(1, PaneShell.WSL, sample: true);
                window.ShowPaneShell(2, PaneShell.CMD, sample: true);
                var native = window.TerminalPaneModels[2];
                var attempts = 0;
                window.MaintenanceReopenShell = (shell, distro) =>
                {
                    var result = TerminalViewModel.ForShell(shell, distro, sample: true);
                    if (++attempts == 2) result.ShellStartError = "synthetic failure";
                    return result;
                };
                vm.MaintenanceRestart.Persist();
                Assert.NotEmpty(vm.MaintenanceRestart.RestoreShells());
                var first = window.TerminalPaneModels[0];
                var failed = window.TerminalPaneModels[1];
                Assert.Empty(vm.MaintenanceRestart.RestoreShells());
                Assert.Equal(3, attempts);
                Assert.Same(first, window.TerminalPaneModels[0]);
                Assert.NotSame(failed, window.TerminalPaneModels[1]);
                Assert.Same(native, window.TerminalModel);
            }
            finally { window.Close(); }
        });
    }

    [Fact]
    public void MaintenanceRestoresOnlyExistingWslShellsAndKeepsNativePanes()
    {
        UiSession.Run(() =>
        {
            var vm = CreateVm();
            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                window.SetTerminalLayout(TerminalLayout.Grid2x2Id);
                window.ShowPaneShell(0, PaneShell.WSL, sample: true);
                window.ShowPaneShell(1, PaneShell.CMD, sample: true);
                window.ShowPaneShell(2, PaneShell.PowerShell, sample: true);
                var before = window.TerminalPaneModels.ToArray();
                var reopened = new List<PaneShell>();
                window.MaintenanceReopenShell = (shell, distro) =>
                { reopened.Add(shell); return TerminalViewModel.ForShell(shell, distro, sample: true); };
                vm.MaintenanceRestart.Persist();
                vm.MaintenanceRestart.RestoreShells();
                Assert.Equal(new[] { PaneShell.WSL }, reopened);
                Assert.NotSame(before[0], window.TerminalPaneModels[0]);
                Assert.Same(before[1], window.TerminalPaneModels[1]);
                Assert.Same(before[2], window.TerminalPaneModels[2]);
                Assert.Same(before[2], window.TerminalModel);
                vm.MaintenanceRestart.Persist();
                window.ClearPaneTab(0);
                vm.MaintenanceRestart.RestoreShells();
                Assert.Single(reopened);
                Assert.Null(window.TerminalPaneModels[0]);
            }
            finally { window.Close(); }
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PickerListsStatisticsThenSupportedUtilitiesBeforeInactiveTabs(bool issueflow)
    {
        var choices = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = CreateVm();
            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.TerminalViewControl.IssueflowEnabled = issueflow;
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Dispatcher.UIThread.RunJobs();
                var combo = window.TerminalViewControl.PaneViews[0].FindControl<ComboBox>("TabSwitch")!;
                return combo.ItemsSource!.Cast<PaneTabChoice>().ToList();
            }
            finally { window.Close(); }
        });

        if (issueflow)
        {
            Assert.Equal(PaneTabChoice.Kind.Issueflow, choices[5].ItemKind);
            Assert.Equal("Issueflow.", choices[5].Name);
            choices.RemoveAt(5);
        }
        Assert.Equal(PaneTabChoice.Kind.Webpage, choices[5].ItemKind);
        Assert.Equal("Webbsida", choices[5].Name);
        choices.RemoveAt(5);
        Assert.Equal(7, choices.Count);
        Assert.Equal(PaneTabChoice.Kind.Active, choices[0].ItemKind);
        Assert.Equal("Atlas", choices[0].Name);
        Assert.Equal(PaneTabChoice.Kind.Active, choices[1].ItemKind);
        Assert.Equal("Boreal", choices[1].Name);
        Assert.Equal(PaneTabChoice.Kind.Shell, choices[2].ItemKind);
        Assert.Equal("Terminal", choices[2].Name);
        Assert.Equal(PaneTabChoice.Kind.Empty, choices[3].ItemKind);
        Assert.Equal("Tom ruta", choices[3].Name);
        Assert.Equal(PaneTabChoice.Kind.Statistics, choices[4].ItemKind);
        Assert.Equal("Statistik", choices[4].Name);
        Assert.Equal(PaneTabChoice.Kind.Divider, choices[5].ItemKind);
        Assert.False(choices[5].IsSelectable);
        Assert.Equal(PaneTabChoice.Kind.Inactive, choices[6].ItemKind);
        Assert.Equal("Cirrus", choices[6].Name);
        Assert.True(choices[6].ItemOpacity < 1.0);
    }

    [Fact]
    public void ClickingIssueflowKeepsTheOtherPaneAndSwitchingBackRemovesTheWebView() => UiSession.Run(() =>
    {
        Loc.Use("en");
        var vm = CreateVm();
        var window = new MainWindow(vm) { Width = 1600, Height = 960 };
        window.OpenPaneShell = (_, _) => throw new InvalidOperationException("Issueflow must not open a shell.");
        var view = window.TerminalViewControl;
        view.IssueflowEnabled = true;
        window.Show();
        try
        {
            window.OpenTerminalView(vm.Tabs[0]);
            Dispatcher.UIThread.RunJobs();
            var other = window.TerminalPaneModels[0];
            var pane = view.PaneViews[1];
            var picker = pane.FindControl<ComboBox>("TabSwitch")!;
            var host = pane.FindControl<Decorator>("IssueflowHost")!;
            Assert.Null(host.Child);
            picker.IsDropDownOpen = true;
            Dispatcher.UIThread.RunJobs();
            var items = picker.GetRealizedContainers().OfType<ComboBoxItem>().ToList();
            var issueflow = items.FindIndex(row => row.Content is PaneTabChoice { IsIssueflow: true, Name: "Issueflow." });
            Assert.Equal("Statistics", Assert.IsType<PaneTabChoice>(items[issueflow - 1].Content).Name);
            var logo = Assert.Single(items[issueflow].GetVisualDescendants().OfType<Border>(),
                b => b.Classes.Contains("issueflow-icon") && b.IsEffectivelyVisible);
            var root = TopLevel.GetTopLevel(logo)!;
            var point = logo.TranslatePoint(new Point(20, 20), root)!.Value;
            root.MouseMove(point);
            root.MouseDown(point, Avalonia.Input.MouseButton.Left);
            root.MouseUp(point, Avalonia.Input.MouseButton.Left);
            Dispatcher.UIThread.RunJobs();
            Assert.False(picker.IsDropDownOpen);
            Assert.Same(other, window.TerminalPaneModels[0]);
            Assert.True(vm.Tabs[1].IsRunning);
            var model = window.TerminalPaneModels[1]!;
            Assert.True(model.IsIssueflow);
            Assert.Equal("Issueflow.", model.Title);
            Assert.False(pane.TerminalCanvas.IsEffectivelyVisible);
            Assert.False(pane.FindControl<Button>("AgentButton")!.IsEffectivelyVisible);
            var web = Assert.IsType<IssueflowView>(host.Child);
            Assert.True(web.IsEffectivelyVisible);
            view.ToggleMaximizedPane(1);
            view.ToggleMaximizedPane(1);
            Assert.Same(web, host.Child);

            window.ReconcileTerminalLayout(new Size(620, 320));
            Dispatcher.UIThread.RunJobs();
            Assert.Same(model, Assert.Single(window.TerminalPaneModels));
            Assert.Null(host.Child);
            var single = view.PaneViews[0];
            picker = single.FindControl<ComboBox>("TabSwitch")!;
            Assert.True(Assert.IsType<PaneTabChoice>(picker.SelectedItem).IsIssueflow);
            picker.SelectedItem = picker.ItemsSource!.Cast<PaneTabChoice>().Single(c => c.Tab == vm.Tabs[1]);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(vm.Tabs[1], window.TerminalViewTab);
            Assert.Null(single.FindControl<Decorator>("IssueflowHost")!.Child);
            Assert.DoesNotContain(picker.ItemsSource!.Cast<PaneTabChoice>(), c => c.IsIssueflow);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void IssueflowIsOptInAndDisablingItDetachesEveryWebView(bool shrink) => UiSession.Run(() =>
    {
        var vm = CreateVm();
        vm.TerminalLayout = TerminalLayout.Grid2x2Id;
        var window = new MainWindow(vm) { Width = 1600, Height = 960 };
        var view = window.TerminalViewControl;
        window.Show();
        try
        {
            window.OpenTerminalView(vm.Tabs[0]);
            Dispatcher.UIThread.RunJobs();
            static bool OffersIssueflow(TerminalPaneView pane) =>
                pane.FindControl<ComboBox>("TabSwitch")!.ItemsSource!.Cast<PaneTabChoice>().Any(c => c.IsIssueflow);
            Assert.False(view.IssueflowEnabled);
            Assert.DoesNotContain(view.PaneViews, OffersIssueflow);
            var first = window.TerminalPaneModels[0];
            window.ShowPaneIssueflow(0);
            Assert.Same(first, window.TerminalPaneModels[0]);

            window.SetIssueflowEnabled(true);
            Assert.All(view.PaneViews, pane => Assert.True(OffersIssueflow(pane)));
            window.ShowPaneIssueflow(2);
            window.ShowPaneIssueflow(3);
            if (shrink) window.ReconcileTerminalLayout(new Size(620, 320));
            else view.ToggleMaximizedPane(3);
            Dispatcher.UIThread.RunJobs();
            var hosts = view.PaneViews.Select(p => p.FindControl<Decorator>("IssueflowHost")!).ToList();
            // #773: picking Issueflow again moves it (the panes swap), so one pane shows it.
            Assert.Equal(1, hosts.Count(h => h.Child is IssueflowView));

            window.SetIssueflowEnabled(false);
            Dispatcher.UIThread.RunJobs();
            Assert.All(hosts, h => Assert.Null(h.Child));
            Assert.DoesNotContain(view.PaneViews, OffersIssueflow);
            Assert.Null(window.TerminalModel);
            if (!shrink)
            {
                Assert.True(view.IsPaneMaximized);
                Assert.Equal(3, view.FocusedPaneIndex);
                Assert.Same(first, window.TerminalPaneModels[0]);
            }
        }
        finally { window.Close(); }
    });

    [Fact]
    public void UtilityPanesKeepTheirSlotAndIssueflowItsMaximizedStateAfterTheMainPage() => UiSession.Run(() =>
    {
        // #746: Issueflow and Statistik stay in their panes when the view closes and opens again; a maximized Issueflow too.
        var vm = CreateVm();
        vm.ReadTokenStatistics = (_, _, _, _, _, _, _) => Task.FromResult(new TokenReport(TokenReportState.Available, []));
        vm.TerminalLayout = TerminalLayout.Grid2x2Id;
        var window = new MainWindow(vm) { Width = 1600, Height = 960 };
        var view = window.TerminalViewControl;
        window.Show();
        try
        {
            window.SetIssueflowEnabled(true);
            window.OpenTerminalView(vm.Tabs[0]);
            Dispatcher.UIThread.RunJobs();
            window.ShowPaneIssueflow(2);
            window.ShowPaneStatistics(3);
            view.ToggleMaximizedPane(2);
            Assert.Equal(["t-atlas", "t-boreal", TerminalLayout.IssueflowSlotId, TerminalLayout.StatisticsSlotId], vm.TerminalPaneTabs);

            window.CloseTerminalView();
            Assert.True(vm.IssueflowView.Maximized);
            window.OpenTerminalView(vm.Tabs[1]);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(vm.Tabs[0], window.TerminalPaneModels[0]!.Tab);
            Assert.Same(vm.Tabs[1], window.TerminalPaneModels[1]!.Tab);
            Assert.True(window.TerminalPaneModels[2]!.IsIssueflow);
            Assert.True(window.TerminalPaneModels[3]!.IsStatistics);
            Assert.True(view.IsPaneMaximized);
            Assert.Equal(2, view.FocusedPaneIndex);
            Assert.IsType<IssueflowView>(view.PaneViews[2].FindControl<Decorator>("IssueflowHost")!.Child);

            // Restored and closed: not maximized next time. While Issueflow is off its pane stays empty and keeps the slot.
            view.ToggleMaximizedPane();
            window.CloseTerminalView();
            Assert.False(vm.IssueflowView.Maximized);
            window.SetIssueflowEnabled(false);
            window.OpenTerminalView(vm.Tabs[0]);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(window.TerminalPaneModels[2]);
            Assert.False(view.IsPaneMaximized);
            Assert.Equal(TerminalLayout.IssueflowSlotId, vm.TerminalPaneTabs[2]);
            window.SetIssueflowEnabled(true);
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.TerminalPaneModels[2]!.IsIssueflow);
            Assert.IsType<IssueflowView>(view.PaneViews[2].FindControl<Decorator>("IssueflowHost")!.Child);

            // Another choice for the pane forgets the slot.
            window.ClearPaneTab(2);
            window.ShowPaneIssueflow(3);
            Assert.Equal(["t-atlas", "t-boreal", "", TerminalLayout.IssueflowSlotId], vm.TerminalPaneTabs);
            window.CloseTerminalView();
            window.OpenTerminalView(vm.Tabs[0]);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(window.TerminalPaneModels[2]);
            Assert.True(window.TerminalPaneModels[3]!.IsIssueflow);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData("minimized")]
    [InlineData("hidden")]
    [InlineData("covered-by-maximized-pane")]
    public void UnseenStatisticsReadNoTokensAndRefreshAtOnceWhenShownAgain(string unseen) => UiSession.Run(() =>
    {
        // #754: thirty minutes of ticks while nobody can see the pane read nothing; showing it again does not wait five minutes.
        var vm = CreateVm();
        var clock = DateTimeOffset.UtcNow;
        vm.LimitsClock = () => clock;
        vm.PollClock = () => clock.UtcDateTime;
        var reads = 0;
        vm.ReadTokenStatistics = (_, _, _, _, _, _, _) =>
        {
            reads++;
            return Task.FromResult(new TokenReport(TokenReportState.Available, []));
        };
        vm.TerminalLayout = TerminalLayout.Grid2x2Id;
        var window = new MainWindow(vm) { Width = 1600, Height = 960 };
        var view = window.TerminalViewControl;
        window.Show();
        try
        {
            window.OpenTerminalView(vm.Tabs[0]);
            Dispatcher.UIThread.RunJobs();
            window.ShowPaneStatistics(3);
            Dispatcher.UIThread.RunJobs();
            var statistics = window.TerminalPaneModels[3]!.Statistics!;
            var first = reads;
            Assert.True(first > 0);

            void Change(bool hide)
            {
                if (unseen == "minimized") window.WindowState = hide ? WindowState.Minimized : WindowState.Normal;
                else if (unseen == "hidden") { if (hide) window.Hide(); else window.Show(); }
                else view.ToggleMaximizedPane(hide ? 0 : null);
                Dispatcher.UIThread.RunJobs();
            }

            Change(true);
            for (var minute = 0; minute < 30; minute++)
            {
                clock = clock.AddMinutes(1);
                statistics.Update(clock.UtcDateTime);
            }
            Assert.Equal(first, reads);

            Change(false);
            Assert.Equal(2 * first, reads);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void StatisticsInTheFourthPaneLeavesThreeTerminalsAloneAndReleasesItsView() => UiSession.Run(() =>
    {
        Loc.Use("en");
        var vm = CreateVm();
        vm.ReadTokenStatistics = (_, _, _, _, _, now, _) => Task.FromResult(new TokenReport(TokenReportState.Available,
            [new(now, "unused-model", null, 20, 7)]));
        var third = vm.Tabs[2];
        third.Enabled = true;
        third.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab3");
        third.LaunchedAs = third.ToConfig(forLaunch: true);
        third.SetState(TabState.Running, null, activity: Activity.Idle);
        var window = new MainWindow(vm) { Width = 1600, Height = 960 };
        window.OpenPaneShell = (_, _) => throw new InvalidOperationException("Statistics must not open a shell.");
        window.Show();
        try
        {
            window.SetTerminalLayout("grid-2x2");
            window.OpenTerminalView(vm.Tabs[0]);
            Dispatcher.UIThread.RunJobs();
            var terminals = window.TerminalPaneModels.Take(3).ToArray();
            Assert.All(terminals, m => Assert.NotNull(m?.Tab));
            Assert.Null(window.TerminalPaneModels[3]);
            var pane = window.TerminalViewControl.PaneViews[3];
            var picker = pane.FindControl<ComboBox>("TabSwitch")!;
            var choice = picker.ItemsSource!.Cast<PaneTabChoice>().Single(c => c.IsStatistics);
            Assert.Equal("Statistics", choice.Name);
            picker.SelectedItem = choice;
            Dispatcher.UIThread.RunJobs();
            var statistics = Assert.IsType<PaneStatistics>(window.TerminalPaneModels[3]!.Statistics);
            Assert.Contains(statistics.Groups.SelectMany(g => g.Models), m => m.Name == "unused-model" && m.Tokens == 27);
            Assert.DoesNotContain(statistics.Groups.SelectMany(g => g.Models), m => m.Name == "claude-haiku-5-5");
            Assert.True(pane.FindControl<ContentControl>("StatisticsHost")!.IsEffectivelyVisible);
            Assert.False(pane.FindControl<TerminalCanvas>("Canvas")!.IsEffectivelyVisible);
            Assert.True(((PaneTabChoice)picker.SelectedItem!).IsStatistics);
            Assert.Equal(terminals, window.TerminalPaneModels.Take(3));
            window.TerminalViewControl.ToggleMaximizedPane(3);
            window.TerminalViewControl.ToggleMaximizedPane(3);
            Assert.Same(statistics, window.TerminalPaneModels[3]!.Statistics);
            picker.SelectedItem = picker.ItemsSource!.Cast<PaneTabChoice>().Single(c => c.IsEmpty);
            Dispatcher.UIThread.RunJobs();
            Assert.Null(window.TerminalPaneModels[3]);
            Assert.Null(pane.FindControl<ContentControl>("StatisticsHost")!.Content);
            Assert.Equal(terminals, window.TerminalPaneModels.Take(3));
        }
        finally { window.Close(); }
    });

    [Fact]
    public void StatisticsReflowsWithoutLosingTheFilterOrScrollPosition() => UiSession.Run(() =>
    {
        var vm = CreateVm();
        var stats = vm.OpenPaneStatistics(sample: true);
        var pane = new PaneStatisticsView { DataContext = stats };
        var window = new Window { Width = 700, Height = 350, Content = pane };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            var scroll = pane.FindControl<ScrollViewer>("Scroller")!;
            var quotas = pane.FindControl<Border>("Quotas")!;
            var tokens = pane.FindControl<Border>("Tokens")!;
            var row = pane.FindControl<WrapPanel>("FilterRow")!;
            var button = pane.FindControl<Avalonia.Controls.Primitives.ToggleButton>("Filters")!;
            Assert.True(quotas.IsVisible);
            Assert.Equal(1, Grid.GetColumn(tokens));
            Assert.False(row.IsVisible);
            Assert.True(button.Focus());
            window.KeyPress(Avalonia.Input.Key.Space, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Space, null);
            window.KeyRelease(Avalonia.Input.Key.Space, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Space, null);
            Dispatcher.UIThread.RunJobs();
            Assert.True(row.IsVisible);
            Assert.True(pane.FindControl<QuotaHistoryChart>("QuotaChart")!.ShowChoices);
            var choice = stats.Quota.Tabs[1];
            stats.Quota.SelectedTab = choice;
            button.IsChecked = false;
            window.Width = 340;
            Dispatcher.UIThread.RunJobs();
            Assert.True(button.IsFocused);
            Assert.Equal(1, Grid.GetRow(tokens));
            Assert.True(tokens.Bounds.Top >= quotas.Bounds.Bottom);
            Assert.True(scroll.Extent.Width <= scroll.Viewport.Width + 1);
            Assert.All(pane.GetVisualDescendants().OfType<Sparkline>(), graph => Assert.True(graph.Bounds.Width > 40));
            scroll.Offset = new Vector(0, 60);
            Dispatcher.UIThread.RunJobs();
            var y = scroll.Offset.Y;
            Assert.True(y > 0);
            var accounts = stats.Accounts;
            var groups = stats.Groups;
            stats.Update(DateTime.UtcNow.AddMinutes(6));
            Assert.Same(accounts, stats.Accounts);
            Assert.Same(groups, stats.Groups);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(y, scroll.Offset.Y);
            Assert.Equal(choice.Label, stats.Quota.Selection);
            Assert.False(row.IsVisible);
            window.Width = 1000;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, Grid.GetColumn(tokens));
            Assert.Equal(0, Grid.GetRow(tokens));
            Assert.Equal(choice, stats.Quota.SelectedTab);
            stats.Quota.Reset();
            Assert.Empty(stats.Quota.Selection);
        }
        finally
        {
            window.Close();
            stats.Release();
        }
    });

    [Fact]
    public void FocusedStatisticsSurvivesResizeAndCanSwitchBackToATab() => UiSession.Run(() =>
    {
        var vm = CreateVm();
        var window = new MainWindow(vm) { Width = 1600, Height = 960 };
        window.Show();
        try
        {
            window.OpenTerminalView(vm.Tabs[0]);
            Dispatcher.UIThread.RunJobs();
            window.ShowPaneStatistics(1);
            var shown = window.TerminalPaneModels[1]!;
            Assert.True(shown.IsStatistics);
            Assert.True(vm.Tabs[1].IsRunning);
            window.ReconcileTerminalLayout(new Avalonia.Size(620, 320));
            Dispatcher.UIThread.RunJobs();
            Assert.Same(shown, Assert.Single(window.TerminalPaneModels));
            var picker = window.TerminalViewControl.PaneViews[0].FindControl<ComboBox>("TabSwitch")!;
            Assert.True(((PaneTabChoice)picker.SelectedItem!).IsStatistics);
            picker.SelectedItem = picker.ItemsSource!.Cast<PaneTabChoice>().Single(c => c.Tab == vm.Tabs[1]);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(vm.Tabs[1], window.TerminalViewTab);
            Assert.True(vm.Tabs[0].IsRunning);
        }
        finally { window.Close(); }
    });

    [Fact]
    public void TwoStatisticsPanesShareOneReadPerAccountAndSkipTabPaths() => UiSession.Run(() =>
    {
        var vm = CreateVm();
        var reads = new List<(string, string)>();
        vm.ReadTokenStatistics = (_, agent, account, _, paths, _, _) =>
        {
            Assert.Empty(paths);
            reads.Add((agent, account));
            return Task.FromResult(TokenReport.Without(TokenReportState.Unavailable));
        };
        var first = vm.OpenPaneStatistics(false);
        var second = vm.OpenPaneStatistics(false);
        try
        {
            Assert.Same(first, second);
            Assert.Contains(reads, r => r.Item1 == "codex");
            Assert.Equal(reads.Distinct().Count(), reads.Count);
            var count = reads.Count;
            first.Update(DateTime.UtcNow.AddMinutes(1));
            Assert.Equal(count, reads.Count);
            Assert.Empty(first.Groups);
            Assert.True(first.HasMissing);
            Assert.False(first.HasEmpty);
            first.Update(DateTime.UtcNow.AddMinutes(6));
            Assert.Equal(2 * count, reads.Count);
        }
        finally { first.Release(); second.Release(); }
    });

    [Fact]
    public void ModelBarsShowOnlyModelsWithTokensMeasuredToday()
    {
        var now = DateTimeOffset.Now;
        var report = new TokenReport(TokenReportState.Available, [
            new(now, "alpha", null, 10, 4), new(now, "alpha", null, 2, 4), new(now, "beta", null, 8, 2),
            new(now, "zero", null, 0, 0), new(now.AddDays(-1), "gamma", null, 999, 999)]);
        var rows = PaneStatistics.ModelRows(PaneStatistics.Totals(report, now).Values);
        Assert.Equal(["alpha", "beta"], rows.Select(r => r.Name));
        Assert.Equal([20L, 10L], rows.Select(r => r.Tokens));
        Assert.Equal([100d, 50d], rows.Select(r => r.Share));
    }

    [Fact]
    public void ModelListOmitsAccountsWithoutUsageTodayAndTellsNoUsageFromMissingData()
    {
        Loc.Use("en");
        var now = DateTimeOffset.Now;
        var midnight = TodayUsage.Midnight(now);
        var yesterday = midnight.AddHours(-2);
        PaneStatistics.DailyTotals Day(TokenReportState state, params TokenReading[] readings) => PaneStatistics.Totals(new(state, readings), now);
        PaneStatistics.PaneModelSource Source(string name, PaneStatistics.DailyTotals? report, bool measurable = true) => new(name, measurable, report);
        // Mixed values, a model outside every catalog, a zero total and a model used only yesterday.
        var work = Day(TokenReportState.Available, [new(now, "custom-model", null, 30, 0), new(now, "beta", null, 90, 30),
            new(yesterday, "gamma", null, 500, 0), new(now, "zero", null, 0, 0)]);
        var home = Day(TokenReportState.Partial, [new(now, "beta", null, 6, 0)]);
        var idle = Day(TokenReportState.Available, [new(yesterday, "gamma", null, 7, 0)]);
        // Read before midnight and not yet read again: yesterday's totals.
        var stale = PaneStatistics.Totals(new(TokenReportState.Available, [new(yesterday, "gamma", null, 7, 0)]), yesterday);
        var list = PaneStatistics.ModelList([Source("Codex · work", work), Source("Codex · home", home), Source("Claude", idle),
            Source("Gemini", null, measurable: false), Source("Codex · old", stale)], midnight);
        Assert.Equal(["Codex · work", "Codex · home"], list.Groups.Select(g => g.Name));
        Assert.Equal(["beta", "custom-model"], list.Groups[0].Models.Select(m => m.Name));
        Assert.Equal([120L, 30L], list.Groups[0].Models.Select(m => m.Tokens));
        Assert.Equal([100d, 25d], list.Groups[0].Models.Select(m => m.Share));
        Assert.False(list.Groups[0].HasNote);
        Assert.Equal(Loc.Get("stats.source.partial"), list.Groups[1].Note);
        Assert.Equal(("", ""), (list.Empty, list.Missing));

        // A day without usage, with one account that could not be read.
        var none = PaneStatistics.ModelList([Source("Claude", idle), Source("Codex", Day(TokenReportState.Unavailable))], midnight);
        Assert.Empty(none.Groups);
        Assert.Equal("No measured usage today.", none.Empty);
        Assert.Equal("No token data for Codex.", none.Missing);

        // Only missing data: no claim that nothing was used.
        var missing = PaneStatistics.ModelList([Source("Codex", Day(TokenReportState.Unavailable)), Source("Claude", Day(TokenReportState.Shared))], midnight);
        Assert.Equal(("", "No token data for Codex, Claude."), (missing.Empty, missing.Missing));

        // After midnight, before the next read, and with no measurable account at all.
        var waiting = PaneStatistics.ModelList([Source("Codex", stale)], midnight);
        Assert.Equal((0, "", ""), (waiting.Groups.Count, waiting.Empty, waiting.Missing));
        Assert.Equal(Loc.Get("pane.stats.none"), PaneStatistics.ModelList([Source("Gemini", null, measurable: false)], midnight).Empty);
    }

    [Fact]
    public void StatisticsReadsTokensAgainAfterMidnightAndDropsYesterdaysModels() => UiSession.Run(() =>
    {
        var vm = CreateVm();
        var next = TodayUsage.Midnight(TodayUsage.Midnight(DateTimeOffset.Now).AddHours(30));
        var clock = next.AddMinutes(-2);
        vm.LimitsClock = () => clock;
        var reads = 0;
        vm.ReadTokenStatistics = (_, agent, _, _, _, now, since) =>
        {
            reads++;
            Assert.Equal(TodayUsage.Midnight(now), since); // #753: the pane asks for today only
            TokenReading[] readings = agent != "codex" ? [] : now < next ? [new(next.AddMinutes(-3), "late-model", null, 40, 2)]
                : [new(next.AddMinutes(-3), "late-model", null, 40, 2), new(next.AddSeconds(30), "early-model", null, 5, 1)];
            return Task.FromResult(new TokenReport(TokenReportState.Available, readings));
        };
        var statistics = vm.OpenPaneStatistics(false);
        try
        {
            Assert.Equal(["late-model"], statistics.Groups.SelectMany(g => g.Models).Select(m => m.Name));
            var count = reads;
            clock = next.AddMinutes(1);
            statistics.Update(DateTime.UtcNow.AddMinutes(1));
            Assert.Equal(2 * count, reads);
            Assert.Equal(["early-model"], statistics.Groups.SelectMany(g => g.Models).Select(m => m.Name));
            // The Claude account read nothing today, so only the Codex group remains.
            Assert.Single(statistics.Groups);
        }
        finally { statistics.Release(); }
    });

    [Fact]
    public void StatisticsCombinesOnlySimultaneousSamplesAndCountsTheWslGpuOnce()
    {
        var at = DateTime.UtcNow;
        var readings = PaneStatistics.Aggregate([
            new(at, 0.25, 100, new(0.7, true)), new(at, 0.5, 200, new(0.7, true)),
            new(at.AddSeconds(2), 0.1, 150, null)]);
        Assert.Equal(2, readings.Length);
        Assert.Equal(0.75, readings[0].CpuShare);
        Assert.Equal(300, readings[0].MemoryBytes);
        Assert.Equal(new GpuReading(0.7, true), readings[0].Gpu);
        Assert.Null(readings[1].Gpu);
        var cpu = new PaneResource("cpu", "ResourceCpuBrush");
        cpu.Update(at.AddSeconds(2), readings, r => r.CpuShare * 100, "%");
        Assert.Equal(0.75, cpu.Values[^2]);
        Assert.Equal(0.1, cpu.Values[^1]);
        cpu.Update(at.AddSeconds(60), readings, r => r.CpuShare * 100, "%");
        Assert.Null(cpu.Values[^1]);
        Assert.Equal("—", cpu.Current);
    }

    [Fact]
    public void PickingEmptyPaneClearsThePaneAndPersistsEmptySlotWithoutClosingTheTab()
    {
        var (pane1Model, borealStillRunning, savedSlots) = UiSession.Run(() =>
        {
            var vm = CreateVm();
            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Dispatcher.UIThread.RunJobs();
                var combo = window.TerminalViewControl.PaneViews[1].FindControl<ComboBox>("TabSwitch")!;
                var empty = combo.ItemsSource!.Cast<PaneTabChoice>().Single(c => c.IsEmpty);
                combo.SelectedItem = empty;
                Dispatcher.UIThread.RunJobs();
                return (window.TerminalPaneModels[1], vm.Tabs[1].IsRunning, vm.TerminalPaneTabs.ToList());
            }
            finally { window.Close(); }
        });

        Assert.Null(pane1Model);
        Assert.True(borealStillRunning);
        Assert.Equal(["t-atlas"], savedSlots);
    }

    [Fact]
    public void PickingInactiveTabTicksStartsAndShowsItInThatPane()
    {
        var (cirrusEnabled, pane1TabName, launchedCount, cirrusStartingOrRunning) = UiSession.Run(() =>
        {
            var vm = CreateVm();
            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Dispatcher.UIThread.RunJobs();
                var before = TestTerminal.For("Cirrus").Count;
                var combo = window.TerminalViewControl.PaneViews[1].FindControl<ComboBox>("TabSwitch")!;
                var inactive = combo.ItemsSource!.Cast<PaneTabChoice>().Single(c => c.IsInactive && c.Name == "Cirrus");
                combo.SelectedItem = inactive;
                Dispatcher.UIThread.RunJobs();
                var cirrus = vm.Tabs[2];
                return (cirrus.Enabled, window.TerminalPaneModels[1]?.Tab?.Name, TestTerminal.For("Cirrus").Count - before, cirrus.HasOpenTerminal);
            }
            finally { window.Close(); }
        });

        Assert.True(cirrusEnabled);
        Assert.Equal("Cirrus", pane1TabName);
        Assert.True(launchedCount >= 1);
        Assert.True(cirrusStartingOrRunning);
    }

    /// <summary>Upper bound for shell start/exit; generous because parallel test runs can starve them (#480).</summary>
    private static readonly TimeSpan ShellWait = TimeSpan.FromSeconds(30);

    [LinuxFact]
    public void ReplacingRestartingAndClosingShellPanesReapsTheirSessions()
    {
        UiSession.Run(() =>
        {
            var vm = CreateVm();
            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            var shells = new List<System.Diagnostics.Process>();
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                void ChooseShell(int slot)
                {
                    var picker = window.TerminalViewControl.PaneViews[slot].FindControl<ComboBox>("TabSwitch")!;
                    picker.SelectedItem = picker.ItemsSource!.Cast<PaneTabChoice>().Single(c => c.IsShell);
                }
                System.Diagnostics.Process TrackShell(int slot)
                {
                    var model = window.TerminalPaneModels[slot]!;
                    model.Send(" unset HISTFILE; printf '\\nPANE_%d\\n' \"$$\"\r");
                    System.Text.RegularExpressions.Match? match = null;
                    // A login shell under CPU load can take many seconds to start (#480): poll for the marker with a
                    // generous bound instead of busy-spinning against a tight one.
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    while (true)
                    {
                        model.Poll();
                        match = System.Text.RegularExpressions.Regex.Match(model.Emulator.ScreenText(), @"PANE_(\d+)");
                        if (match.Success) break;
                        Assert.True(clock.Elapsed < ShellWait, $"slot {slot}: no shell marker within {ShellWait}");
                        Thread.Sleep(20);
                    }
                    var process = System.Diagnostics.Process.GetProcessById(int.Parse(match!.Groups[1].Value));
                    shells.Add(process);
                    return process;
                }
                // Disposing a session has its shell SIGKILLed before returning (by the relay, or a tree kill after it);
                // the wait only covers the reaping becoming visible on a loaded machine, so a leaked shell still fails.
                static void Reaped(System.Diagnostics.Process shell, string which) =>
                    Assert.True(shell.WaitForExit(ShellWait), $"{which} shell {shell.Id} still running after {ShellWait}");
                ChooseShell(1);
                var first = TrackShell(1);
                var restart = window.TerminalViewControl.PaneViews[1].FindControl<Button>("ShellRestart")!;
                restart.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                var second = TrackShell(1);
                Reaped(first, "first");
                window.TerminalViewControl.SetFocusedPane(0);
                window.SetTerminalLayout(TerminalLayout.SingleId);
                Reaped(second, "second");
                ChooseShell(0);
                var third = TrackShell(0);
                window.SwitchPaneTab(0, vm.Tabs[0]);
                Reaped(third, "third");
                ChooseShell(0);
                var fourth = TrackShell(0);
                window.CloseTerminalView();
                Reaped(fourth, "fourth");
            }
            finally
            {
                window.Close();
                foreach (var shell in shells)
                {
                    if (!shell.HasExited) shell.Kill(entireProcessTree: true);
                    shell.WaitForExit();
                    shell.Dispose();
                }
            }
        });
    }

    [Fact]
    public void ShellControlsReplaceAgentControlsAndPickerRefreshDoesNotReplaceTheSession()
    {
        UiSession.Run(() =>
        {
            var vm = CreateVm();
            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                window.ShowPaneShell(0, PaneShellSession.Choices[0], sample: true);
                Dispatcher.UIThread.RunJobs();
                var pane = window.TerminalViewControl.PaneViews[0];
                var model = pane.Model;
                Assert.True(model?.IsShell);
                Assert.True(pane.FindControl<ComboBox>("ShellSwitch")!.IsVisible);
                Assert.False(pane.FindControl<Button>("AgentButton")!.IsVisible);
                var content = pane.FindControl<ComboBox>("TabSwitch")!;
                content.IsDropDownOpen = true;
                content.IsDropDownOpen = false;
                Assert.True(((PaneTabChoice)content.SelectedItem!).IsShell);
                Assert.Same(model, pane.Model);
                window.SetTerminalLayout("three");
                Assert.Contains(model, window.TerminalPaneModels);
                window.SwitchPaneTab(0, vm.Tabs[0]);
                Assert.False(window.TerminalViewControl.PaneViews[0].FindControl<ComboBox>("ShellSwitch")!.IsVisible);
                Assert.True(window.TerminalViewControl.PaneViews[0].FindControl<Button>("AgentButton")!.IsVisible);
            }
            finally { window.Close(); }
        });
    }

    /// <summary>
    /// #438: the 1-pane view is one <see cref="TerminalPaneView"/> under the view's own title row. Its picker lists the running tabs only
    /// (no *Empty pane*, divider or inactive tabs), carries the 1-pane tooltip, shows no focus frame, and a pick switches the view's tab.
    /// </summary>
    [Fact]
    public void SinglePanePickerListsRunningTabsAndTerminalAndAPickSwitchesTheView()
    {
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = CreateVm();
            vm.TerminalLayout = TerminalLayout.SingleId;
            var window = new MainWindow(vm) { Width = 1600, Height = 960 };
            window.Show();
            try
            {
                window.OpenTerminalView(vm.Tabs[0]);
                Dispatcher.UIThread.RunJobs();
                var view = window.TerminalViewControl;
                var pane = view.PaneViews.Single();
                var combo = pane.FindControl<ComboBox>("TabSwitch")!;
                var names = combo.ItemsSource!.Cast<PaneTabChoice>().Select(c => (c.ItemKind, c.Name)).ToList();
                var tip = ToolTip.GetTip(combo) as string;
                var focusFrame = pane.IsPaneFocused;
                var title = view.FindControl<TextBlock>("LayoutTitle");
                combo.SelectedItem = combo.ItemsSource!.Cast<PaneTabChoice>().Single(c => c.Name == "Boreal");
                Dispatcher.UIThread.RunJobs();
                return (names, tip, focusFrame, title, shown: window.TerminalViewTab?.Name, panes: view.PaneViews.Count);
            }
            finally { window.Close(); }
        });

        Assert.Equal([(PaneTabChoice.Kind.Active, "Atlas"), (PaneTabChoice.Kind.Active, "Boreal"), (PaneTabChoice.Kind.Shell, "Terminal")], r.names);
        Assert.Equal(Loc.Get("terminal.switch.tip"), r.tip);
        Assert.False(r.focusFrame);
        Assert.Null(r.title);
        Assert.Equal("Boreal", r.shown);
        Assert.Equal(1, r.panes);
    }

    [Fact]
    public void ThePaneStepKeysAreCtrlAltWithTheArrowsOrPageUpDownOnly()
    {
        const Avalonia.Input.KeyModifiers ctrl = Avalonia.Input.KeyModifiers.Control, alt = Avalonia.Input.KeyModifiers.Alt, shift = Avalonia.Input.KeyModifiers.Shift;
        Assert.Equal(1, TerminalInput.PaneStep(Avalonia.Input.Key.Right, ctrl | alt));
        Assert.Equal(-1, TerminalInput.PaneStep(Avalonia.Input.Key.Left, ctrl | alt));
        // #644: GNOME takes Ctrl+Alt+Left/Right, so Ctrl+Alt+PageUp/PageDown does the same (PageUp = previous, PageDown = next).
        Assert.Equal(1, TerminalInput.PaneStep(Avalonia.Input.Key.PageDown, ctrl | alt));
        Assert.Equal(-1, TerminalInput.PaneStep(Avalonia.Input.Key.PageUp, ctrl | alt));
        Assert.Equal(1, TerminalInput.PaneStep(Avalonia.Input.Key.PageDown, ctrl | alt | Avalonia.Input.KeyModifiers.Meta));
        foreach (var key in new[] { Avalonia.Input.Key.Right, Avalonia.Input.Key.Left, Avalonia.Input.Key.PageDown, Avalonia.Input.Key.PageUp })
            foreach (var mods in new[] { ctrl, alt, shift, ctrl | shift, alt | shift, ctrl | alt | shift, default }) // the agents' and the tab step's own keys
                Assert.Equal(0, TerminalInput.PaneStep(key, mods));
        Assert.Equal(0, TerminalInput.PaneStep(Avalonia.Input.Key.Up, ctrl | alt));
        Assert.Equal(0, TerminalInput.PaneStep(Avalonia.Input.Key.Home, ctrl | alt));
    }

    /// <summary>#644: Ctrl+Alt+PageUp/PageDown is the pane step; the tab step (plain Ctrl+PageUp/PageDown) must not take it, in either order of the two checks.</summary>
    [Fact]
    public void TheTabStepDoesNotTakeCtrlAltPageUpDown()
    {
        const Avalonia.Input.KeyModifiers ctrl = Avalonia.Input.KeyModifiers.Control, alt = Avalonia.Input.KeyModifiers.Alt;
        foreach (var key in new[] { Avalonia.Input.Key.PageUp, Avalonia.Input.Key.PageDown })
        {
            Assert.Equal(0, TerminalInput.TabStep(key, ctrl | alt));
            Assert.NotEqual(0, TerminalInput.PaneStep(key, ctrl | alt));
            Assert.NotEqual(0, TerminalInput.TabStep(key, ctrl));
            Assert.Equal(0, TerminalInput.PaneStep(key, ctrl));
        }
    }

    /// <summary>#543: the keys take the focused pane round the running tabs, the terminal and the empty pane, and never start an inactive tab.</summary>
    [Fact]
    public void TheKeysStepTheFocusedPaneThroughRunningTabsTerminalAndEmptyPane() => UiSession.Run(() =>
    {
        var vm = CreateVm();
        vm.TerminalLayout = TerminalLayout.SplitHId;
        var window = new MainWindow(vm) { Width = 1600, Height = 960 };
        var opened = new List<TerminalViewModel>();
        window.OpenPaneShell = (shell, distro) => { var m = TerminalViewModel.ForShell(shell, distro, sample: true); opened.Add(m); return m; };
        window.TerminalViewControl.IssueflowEnabled = true;
        window.Show();
        try
        {
            window.OpenTerminalView(vm.Tabs[0]);
            Dispatcher.UIThread.RunJobs();
            var starts = TestTerminal.For("Cirrus").Count;
            string Shown(int pane) => window.TerminalPaneModels[pane] is not { } m ? "empty" : m.IsShell ? "terminal" : m.IsStatistics ? "statistics" : m.IsIssueflow ? "issueflow" : m.IsWebpage ? "webpage" : m.Tab!.Name;
            void Press(Avalonia.Input.Key key, Avalonia.Input.PhysicalKey physical)
            {
                window.KeyPress(key, Avalonia.Input.RawInputModifiers.Control | Avalonia.Input.RawInputModifiers.Alt, physical, null);
                Dispatcher.UIThread.RunJobs();
            }
            void Next() => Press(Avalonia.Input.Key.Right, Avalonia.Input.PhysicalKey.ArrowRight);
            void Previous() => Press(Avalonia.Input.Key.Left, Avalonia.Input.PhysicalKey.ArrowLeft);

            Assert.Equal(("Atlas", "Boreal"), (Shown(0), Shown(1)));
            var otherPane = window.TerminalPaneModels[1];
            Next(); // Boreal is already shown: leave its pane alone (#547).
            Assert.Equal(("terminal", "Boreal"), (Shown(0), Shown(1)));
            Next();
            Assert.Equal("empty", Shown(0));
            Next();
            Assert.Equal("statistics", Shown(0));
            Next();
            Assert.Equal("issueflow", Shown(0));
            Next();
            Assert.Equal("webpage", Shown(0));
            Next(); // round, past the inactive Cirrus
            Assert.Equal(("Atlas", "Boreal"), (Shown(0), Shown(1)));
            Previous();
            Assert.Equal("webpage", Shown(0));
            Previous();
            Assert.Equal("issueflow", Shown(0));
            Previous();
            Assert.Equal("statistics", Shown(0));
            Previous();
            Assert.Equal("empty", Shown(0));
            Previous();
            Assert.Equal("terminal", Shown(0));
            Assert.Equal(2, opened.Count); // the untouched first shell was not kept

            // One the user has typed in goes on and comes back, also by the picker.
            var used = window.TerminalPaneModels[0]!;
            used.Send("make\r");
            Next();
            Assert.Equal("empty", Shown(0));
            Previous();
            Assert.Same(used, window.TerminalPaneModels[0]);
            Next();
            var picker = window.TerminalViewControl.PaneViews[0].FindControl<ComboBox>("TabSwitch")!;
            picker.SelectedItem = picker.ItemsSource!.Cast<PaneTabChoice>().Single(c => c.IsShell);
            Dispatcher.UIThread.RunJobs();
            Assert.Same(used, window.TerminalPaneModels[0]);
            Assert.Equal(2, opened.Count);
            Assert.Same(otherPane, window.TerminalPaneModels[1]);

            Assert.False(vm.Tabs[2].Enabled);
            Assert.Equal(starts, TestTerminal.For("Cirrus").Count);
            Assert.Contains(window.TerminalViewControl.BuildShortcutRows(), r => r.AccessibleName.StartsWith("Ctrl+Alt+PgDn / Ctrl+Alt+PgUp / Ctrl+Alt+→ / Ctrl+Alt+←"));

            // One pane: no empty pane in the round, as in its picker.
            window.SetTerminalLayout(TerminalLayout.SingleId);
            Dispatcher.UIThread.RunJobs();
            window.SwitchPaneTab(0, vm.Tabs[1]);
            Next();
            Assert.Equal("terminal", Shown(0));
            Next();
            Assert.Equal("Atlas", Shown(0));
        }
        finally { window.Close(); }
    });

    /// <summary>#547: both directions skip every other pane, while unused tabs and the special choices stay in the round.</summary>
    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public void SteppingSkipsTabsShownInOtherPanesAndKeepsTheirModels(int step) => UiSession.Run(() =>
    {
        var vm = new MainViewModel(new AppConfig
        {
            TerminalLayout = TerminalLayout.ThreeId,
            Tabs = [.. new[] { "Atlas", "Boreal", "Cirrus", "Delta", "Elara" }.Select(name =>
                new TabConfig { Id = "t-" + name, Name = name, Directory = "/srv/" + name, Llm = "claude", Enabled = true })],
        });
        foreach (var tab in vm.Tabs)
        {
            tab.Track = new TabTrack("/s/tab-lib.sh", "/s", "tab" + tab.Name);
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.SetState(TabState.Running, null, activity: Activity.Idle);
        }
        var window = new MainWindow(vm) { Width = 1600, Height = 960 };
        window.OpenPaneShell = (shell, distro) => TerminalViewModel.ForShell(shell, distro, sample: true);
        window.Show();
        try
        {
            window.OpenTerminalView(vm.Tabs[0]);
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(new[] { "Atlas", "Boreal", "Cirrus" }, window.TerminalPaneModels.Select(m => m!.Tab!.Name));
            var first = window.TerminalPaneModels[0];
            var third = window.TerminalPaneModels[2];
            window.TerminalViewControl.SetFocusedPane(1, focusKeyboard: true);
            var expected = step > 0 ? new[] { "Delta", "Elara", "terminal", "empty", "statistics", "webpage", "Boreal" }
                : new[] { "webpage", "statistics", "empty", "terminal", "Elara", "Delta", "Boreal" };
            foreach (var name in expected)
            {
                window.KeyPress(step > 0 ? Avalonia.Input.Key.Right : Avalonia.Input.Key.Left,
                    Avalonia.Input.RawInputModifiers.Control | Avalonia.Input.RawInputModifiers.Alt,
                    step > 0 ? Avalonia.Input.PhysicalKey.ArrowRight : Avalonia.Input.PhysicalKey.ArrowLeft, null);
                Dispatcher.UIThread.RunJobs();
                var shown = window.TerminalPaneModels[1];
                Assert.Equal(name, shown is null ? "empty" : shown.IsShell ? "terminal" : shown.IsStatistics ? "statistics" : shown.IsWebpage ? "webpage" : shown.Tab!.Name);
                Assert.Same(shown, window.TerminalModel); // focus stays in the pane being changed
                Assert.Same(first, window.TerminalPaneModels[0]);
                Assert.Same(third, window.TerminalPaneModels[2]);
            }
        }
        finally { window.Close(); }
    });

    /// <summary>#543: a shell that was stepped past ends with the view, so none is left behind.</summary>
    [LinuxFact]
    public void AShellThatWasSteppedPastEndsWithTheView() => UiSession.Run(() =>
    {
        var vm = CreateVm();
        var window = new MainWindow(vm) { Width = 1600, Height = 960 };
        System.Diagnostics.Process? shell = null;
        window.Show();
        try
        {
            window.OpenTerminalView(vm.Tabs[0]);
            window.ShowPaneShell(0, PaneShellSession.Choices[0]);
            var model = window.TerminalPaneModels[0]!;
            model.Send(" unset HISTFILE; printf '\\nPANE_%d\\n' \"$$\"\r");
            System.Text.RegularExpressions.Match match;
            var clock = System.Diagnostics.Stopwatch.StartNew();
            while (!(match = System.Text.RegularExpressions.Regex.Match(model.Emulator.ScreenText(), @"PANE_(\d+)")).Success)
            {
                Assert.True(clock.Elapsed < ShellWait, "no shell marker");
                model.Poll();
                Thread.Sleep(20);
            }
            shell = System.Diagnostics.Process.GetProcessById(int.Parse(match.Groups[1].Value));
            window.StepPane(1);
            Assert.Null(window.TerminalPaneModels[0]);
            Assert.False(shell.WaitForExit(300));
            window.CloseTerminalView();
            Assert.True(shell.WaitForExit(ShellWait));
        }
        finally
        {
            window.Close();
            if (shell is { HasExited: false }) shell.Kill(entireProcessTree: true);
            shell?.Dispose();
        }
    });

    [Fact]
    public void WebpageUsesOneSavedSlotAndTheLastSubmittedAddress() => UiSession.Run(() =>
    {
        var vm = CreateVm();
        var window = new MainWindow(vm) { Width = 1600, Height = 960 };
        window.Show();
        try
        {
            window.OpenTerminalView(vm.Tabs[0]);
            Dispatcher.UIThread.RunJobs();
            var pane = window.TerminalViewControl.PaneViews[1];
            var picker = pane.FindControl<ComboBox>("TabSwitch")!;
            picker.SelectedItem = picker.ItemsSource!.Cast<PaneTabChoice>().Single(c => c.IsWebpage);
            Dispatcher.UIThread.RunJobs();
            var web = Assert.IsType<WebpageView>(pane.FindControl<Decorator>("WebpageHost")!.Child);
            var input = web.GetVisualDescendants().OfType<TextBox>().Single();
            input.Text = "https://example.com/first";
            input.Focus();
            window.KeyPress(Avalonia.Input.Key.Enter, Avalonia.Input.RawInputModifiers.None, Avalonia.Input.PhysicalKey.Enter, null);
            Assert.Equal("https://example.com/first", vm.Webpage.Url);
            vm.Webpage.Open("https://example.org/next");
            vm.Webpage.Open("file:///invalid");
            Assert.Equal("https://example.org/next", ConfigStore.Load().WebpageUrl);
            window.ShowPaneWebpage(0);
            Assert.True(window.TerminalPaneModels[0]!.IsWebpage);
            Assert.Single(window.TerminalPaneModels, m => m?.IsWebpage == true);
            Assert.Equal(TerminalLayout.WebpageSlotId, vm.TerminalPaneTabs[0]);
            window.CloseTerminalView();
            window.OpenTerminalView(vm.Tabs[0]);
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.TerminalPaneModels[0]!.IsWebpage);
        }
        finally { window.Close(); }
    });
}
