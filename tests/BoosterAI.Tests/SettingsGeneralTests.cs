using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// Settings → Allmänt split into pages by purpose (#731): every option that was on the one long page is on exactly one page,
/// edits survive switching pages and tabs and are saved on close, deep links open the right page, the side navigation works
/// from the keyboard and nothing is cut off at the minimum size or at a high zoom.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public class SettingsGeneralTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-general-" + Guid.NewGuid().ToString("N"));
    private readonly IDisposable _language = TestLanguage.Use("sv");

    public SettingsGeneralTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose()
    {
        _language.Dispose();
        TestFolder.Delete(_root);
    }

    private static MainViewModel Build(AppConfig? config = null)
    {
        config ??= new AppConfig { CheckForUpdates = false };
        if (config.Tabs.Count == 0) config.Tabs = [new TabConfig { Name = "Atlas", Directory = "/srv/atlas", Enabled = true }];
        return new MainViewModel(config);
    }

    private static T WithWindow<T>(MainViewModel vm, Func<SettingsWindow, T> work, double width = 920, double height = 700) =>
        UiSession.Run(() =>
        {
            var window = new SettingsWindow(vm) { Width = width, Height = height };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try { return work(window); }
            finally { window.Close(); }
        });

    private static void Settle(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.UpdateLayout();
        Dispatcher.UIThread.RunJobs();
    }

    private static IEnumerable<T> Shown<T>(Window window) where T : Visual =>
        window.GetVisualDescendants().OfType<T>().Where(c => c.IsEffectivelyVisible && c.Bounds.Height > 0);

    /// <summary>A visible option's identity: a check box's text, otherwise its accessible name.</summary>
    private static string? OptionName(Control c) => c switch
    {
        CheckBox box => box.Content as string,
        ComboBox or NumericUpDown or Slider => AutomationProperties.GetName(c),
        _ => null,
    };

    private static List<string> OptionsShown(Window w) =>
        Shown<Control>(w).Where(c => c is CheckBox or ComboBox or NumericUpDown or Slider)
            .Select(OptionName).OfType<string>().ToList();

    /// <summary>Every option of the former single General page (before #731), by the page that now holds it.</summary>
    private static Dictionary<int, string[]> ExpectedPages() => new()
    {
        [SettingsWindow.GeneralBehavior] =
            [Loc.Get("afterLaunch.title"), Loc.Get("settings.closeButton"), Loc.Get("handoff.setting"), Loc.Get("boost.setting"), Loc.Get("boost.minutes.name")],
        [SettingsWindow.GeneralNotifications] =
            [Loc.Get("settings.notifications"), Loc.Get("settings.approvalNotifications"), Loc.Get("settings.idleNotifications"),
             Loc.Get("settings.soundEffects"), Loc.Get("settings.questionSound"), Loc.Get("settings.soundVolume.name")],
        [SettingsWindow.GeneralQuota] =
            [Loc.Get("settings.quotaWarn"), Loc.Get("settings.quotaWarn.name"), Loc.Get("settings.quotaSaveNotice"), Loc.Get("settings.quotaSaveNotice.name"),
             Loc.Get("settings.usageReport"), Loc.Get("settings.usageReport.name"), Loc.Get("settings.tabStatusChannel"), Loc.Get("settings.tabMessages")],
        [SettingsWindow.GeneralUpdates] = [Loc.Get("settings.updates"), Loc.Get("settings.cliUpdates")],
        [SettingsWindow.GeneralCurrency] = [Loc.Get("account.currency")],
        [SettingsWindow.GeneralExperimental] = [Loc.Get("settings.autoSwitch")],
        [SettingsWindow.GeneralTerminal] = OperatingSystem.IsLinux() ? [Loc.Get("terminal")] : [],
    };

    [Fact]
    public void EveryFormerGeneralOptionIsOnExactlyOneGeneralPage()
    {
        var vm = Build();
        vm.ShowSampleBoost();   // the boost rows show only where BoosterAI can raise priorities
        var pages = WithWindow(vm, w =>
        {
            var found = new Dictionary<int, List<string>>();
            for (var page = 0; page < w.GeneralSections.ItemCount; page++)
            {
                w.ShowGeneral(page);
                Settle(w);
                Assert.Equal(SettingsWindow.GeneralTabIndex, w.SelectedTabIndex);
                Assert.Equal(page, w.SelectedGeneralSectionIndex);
                found[page] = OptionsShown(w);
            }
            return (found, terminal: w.HasGeneralTerminalPage);
        });
        // Linux and the macOS preview have the terminal page; Windows does not (WSL is under Minne och kontext).
        Assert.Equal(OperatingSystem.IsLinux() || OperatingSystem.IsMacOS(), pages.terminal);
        foreach (var (page, expected) in ExpectedPages())
        {
            if (page == SettingsWindow.GeneralTerminal && !pages.terminal) continue;
            Assert.Equal(expected.Order(), pages.found[page].Order());
        }
        var all = pages.found.Values.SelectMany(v => v).ToList();
        Assert.Equal(all.Count, all.Distinct().Count());
    }

    [Fact]
    public void EditsOnSeveralPagesSurviveSwitchingPagesAndTabsAndAreSavedOnClose()
    {
        var vm = Build(new AppConfig { CheckForUpdates = false, AutoUpdateClis = true, Currency = "USD" });
        var shown = WithWindow(vm, w =>
        {
            T On<T>(int page, string name) where T : Control
            {
                w.ShowGeneral(page);
                Settle(w);
                return Shown<T>(w).Single(c => OptionName(c) == name);
            }
            On<ComboBox>(SettingsWindow.GeneralBehavior, Loc.Get("handoff.setting")).SelectedItem = vm.HandoffChoices.Single(c => c.Id == Handoff.Never);
            On<CheckBox>(SettingsWindow.GeneralNotifications, Loc.Get("settings.soundEffects")).IsChecked = false;
            On<NumericUpDown>(SettingsWindow.GeneralQuota, Loc.Get("settings.quotaWarn.name")).Value = 80;
            On<CheckBox>(SettingsWindow.GeneralUpdates, Loc.Get("settings.cliUpdates")).IsChecked = false;
            On<ComboBox>(SettingsWindow.GeneralCurrency, Loc.Get("account.currency")).SelectedItem = vm.CurrencyChoices.Single(c => c.Code == "EUR");
            // Away to other tabs and back: the pages are kept, so the controls still show the edits.
            w.SelectedTabIndex = 3; Settle(w);
            w.SelectedTabIndex = 0; Settle(w);
            return (
                handoff: ((HandoffChoice)On<ComboBox>(SettingsWindow.GeneralBehavior, Loc.Get("handoff.setting")).SelectedItem!).Id,
                sound: On<CheckBox>(SettingsWindow.GeneralNotifications, Loc.Get("settings.soundEffects")).IsChecked,
                warn: On<NumericUpDown>(SettingsWindow.GeneralQuota, Loc.Get("settings.quotaWarn.name")).Value,
                updates: On<CheckBox>(SettingsWindow.GeneralUpdates, Loc.Get("settings.cliUpdates")).IsChecked,
                currency: ((CurrencyChoice)On<ComboBox>(SettingsWindow.GeneralCurrency, Loc.Get("account.currency")).SelectedItem!).Code);
        });
        Assert.Equal((Handoff.Never, (bool?)false, (decimal?)80, (bool?)false, "EUR"), shown);
        // Closing (Klar, Escape or the window's X) saves as before; nothing asks, since these are not guarded edits.
        var saved = ConfigStore.Load();
        Assert.Equal(Handoff.Never, saved.ContextHandoff);
        Assert.False(saved.SoundEffects);
        Assert.Equal(80, saved.QuotaWarnUsedPercent);
        Assert.False(saved.AutoUpdateClis);
        Assert.Equal("EUR", saved.Currency);
    }

    [Fact]
    public void SectionIdsAndDeepLinksOpenTheRightPage()
    {
        // --screenshot --tab general --section <id>: English and Swedish ids, one per page in order.
        for (var page = 0; page < SettingsWindow.GeneralSectionIds.Length; page++)
            foreach (var id in SettingsWindow.GeneralSectionIds[page]) Assert.Equal(page, SettingsWindow.GeneralSectionFor(id));
        Assert.Null(SettingsWindow.GeneralSectionFor("nonexistent"));
        Assert.Null(SettingsWindow.GeneralSectionFor(null));

        var vm = Build();
        vm.ShowSampleAgents(localClisMissing: false, codexConfigMismatch: false);
        var r = WithWindow(vm, w =>
        {
            // The Accounts page's currency pointer opens General → Valuta.
            w.SelectedTabIndex = 4;
            w.SelectedAgentCli = "claude";
            vm.Setup.SelectedAgent!.Section = 3;
            Settle(w);
            var pointer = Shown<Button>(w).Single(b => AutomationProperties.GetName(b) == Loc.Get("account.currency.pointer"));
            pointer.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Settle(w);
            var currency = (w.SelectedTabIndex, w.SelectedGeneralSectionIndex, picker: OptionsShown(w).Contains(Loc.Get("account.currency")));
            // The failed-start banner's terminal settings action on Linux: General → Terminal.
            w.SelectedTabIndex = 0;
            w.ShowGeneral(SettingsWindow.GeneralTerminal);
            Settle(w);
            return (currency, terminal: OptionsShown(w).Contains(Loc.Get("terminal")));
        });
        Assert.Equal((SettingsWindow.GeneralTabIndex, SettingsWindow.GeneralCurrency, true), r.currency);
        Assert.Equal(OperatingSystem.IsLinux(), r.terminal);
    }

    [Fact]
    public void TheSideNavigationChangesPageWithTheArrowKeysAndTabEntersThePage()
    {
        var r = WithWindow(Build(), w =>
        {
            w.ShowGeneral(SettingsWindow.GeneralBehavior);
            Settle(w);
            var first = (ListBoxItem)w.GeneralSections.ContainerFromIndex(0)!;
            Assert.True(first.Focus(NavigationMethod.Tab));
            w.KeyPress(Key.Down, RawInputModifiers.None, PhysicalKey.ArrowDown, null);
            Settle(w);
            var afterDown = (w.SelectedGeneralSectionIndex, OptionsShown(w).Contains(Loc.Get("settings.notifications")));
            w.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
            Settle(w);
            var focused = w.FocusManager?.GetFocusedElement() as Control;
            return (afterDown, focusedInPage: focused is not null && focused.GetVisualAncestors().Contains(w.GeneralPages), focused);
        });
        Assert.Equal((SettingsWindow.GeneralNotifications, true), r.afterDown);
        Assert.True(r.focusedInPage, $"Tab moved focus into the page ({r.focused?.GetType().Name})");
    }

    [Theory]
    [InlineData(100, 640, 400)]
    [InlineData(150, 960, 600)]   // 150 % zoom: the same 640x400 layout
    public void NoGeneralPageIsCutOffAtTheMinimumWidthOrAtAHighZoom(int zoom, double width, double height)
    {
        var vm = Build(new AppConfig { CheckForUpdates = false, MainZoomPercent = zoom, MainZoomAuto = false });
        vm.ShowSampleBoost();
        var overflows = WithWindow(vm, w =>
        {
            // A zoomed window opens at its zoomed size; shrink it to the zoomed minimum afterwards.
            w.Width = width;
            w.Height = height;
            Settle(w);
            var found = new List<string>();
            for (var page = 0; page < w.GeneralSections.ItemCount; page++)
            {
                w.ShowGeneral(page);
                Settle(w);
                // 640 − 2 × 12 window margin − 168 navigation − 24 gap: the zoomed window is laid out as the unzoomed minimum.
                if (page == 0 && Math.Abs(w.GeneralPages.Bounds.Width - 424) > 1) found.Add($"laid out {w.GeneralPages.Bounds.Width:0} wide, not 424");
                var scroll = (ScrollViewer)w.GeneralPages.Children[page];
                var right = scroll.Viewport.Width + 0.5;
                foreach (var c in scroll.GetVisualDescendants().OfType<Control>().Where(c => c.IsEffectivelyVisible && c is TextBlock or CheckBox or ComboBox or NumericUpDown or Slider))
                {
                    var at = c.TranslatePoint(new Point(c.Bounds.Width, 0), scroll);
                    if (at is { } p && p.X > right) found.Add($"{page}: {c.GetType().Name} {OptionName(c) ?? (c as TextBlock)?.Text} ends at {p.X:0} > {right:0}");
                }
                // No text is cut off: long labels, help texts and check box texts wrap rather than run past the page.
                foreach (var text in scroll.GetVisualDescendants().OfType<TextBlock>().Where(t => t.IsEffectivelyVisible && t.Bounds.Width > 0))
                    if (text.TextLayout.Width > text.Bounds.Width + 1 || text.TextLayout.Height > text.Bounds.Height + 1)
                        found.Add($"{page}: '{text.Text}' needs {text.TextLayout.Width:0}x{text.TextLayout.Height:0}, has {text.Bounds.Width:0}x{text.Bounds.Height:0}");
            }
            // Each navigation entry fits its 168 px column.
            foreach (var item in w.GeneralSections.GetVisualDescendants().OfType<ListBoxItem>())
                if (item.GetVisualDescendants().OfType<TextBlock>().FirstOrDefault() is { } label && label.DesiredSize.Width > item.Bounds.Width - 12)
                    found.Add($"nav: {label.Text} is {label.DesiredSize.Width:0} wide");
            return found;
        }, width, height);
        Assert.True(overflows.Count == 0, string.Join("\n", overflows));
    }

    [Fact]
    public void TheNavigationLabelsFitTheColumnInBothLanguages()
    {
        foreach (var language in Loc.Languages)
        {
            using var _ = TestLanguage.Use(language);
            var widths = WithWindow(Build(), w =>
            {
                Settle(w);
                return w.GeneralSections.GetVisualDescendants().OfType<ListBoxItem>()
                    .Select(i => (Text: (string)i.Content!, Need: i.GetVisualDescendants().OfType<TextBlock>().First().DesiredSize.Width, Room: i.Bounds.Width - 24))
                    .ToList();
            });
            Assert.All(widths, x => Assert.True(x.Need <= x.Room, $"{language}: '{x.Text}' needs {x.Need:0} of {x.Room:0}"));
        }
    }
}
