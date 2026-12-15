using System.ComponentModel;
using Avalonia.Controls;
using Avalonia.Threading;

namespace BoosterAI;

/// <summary>
/// The keyboard shortcut hints (#533, #537): one at a time on the page that shows, beside the button that does the same where there is one
/// (<see cref="HintPlacer"/>). Without room beside it, a hint goes to the page's fixed place (#560): centred at the top of the header row,
/// and on the start page, when the header has no room either, the footer beside the version. The start page's hint about the consoles lies
/// under the tabs' names, in space the list and the model gauges leave free (<see cref="GaugeDock"/>), else in the footer. Nothing moves
/// or is counted while the window is hidden.
/// </summary>
public partial class MainWindow
{
    internal static readonly TimeSpan HintPace = TimeSpan.FromSeconds(2);
    private readonly ShortcutHints _hints = new();
    private DispatcherTimer? _hintTimer;

    /// <summary>Whether the user can see the window; tests replace it, since a headless window has no handle for Windows to look at.</summary>
    internal Func<bool>? HintsVisible { get; set; }

    private ShimmerText[] HintLines => [ShortcutHint, FooterHint, HeaderHint, TerminalPage.Hint.Line, UsageDetail.Hint.Line, AccountStatisticsPage.Hint.Line];

    /// <summary>The line that shows the hint now; null while none has room or hints are off.</summary>
    internal ShimmerText? HintText => HintLines.FirstOrDefault(l => l.IsEffectivelyVisible && l.Opacity > 0 && l.Text is { Length: > 0 }
        && (!ReferenceEquals(l, ShortcutHint) || ListDock.HintShown));

    private bool HintsOn => _vm.ShowShortcutHints;

    private void SetUpHints()
    {
        _hintTimer = new DispatcherTimer(HintPace, DispatcherPriority.Background, (_, _) => HintTick(DateTime.UtcNow));
        _vm.PropertyChanged += OnHintVmPropertyChanged;
        ListDock.HintShownChanged += () => Dispatcher.UIThread.Post(PlaceHint);
        // A resize or a changed header moves what the hint keeps clear of.
        LayoutUpdated += (_, _) => { if (HintsOn) PlaceHint(); };
        Closed += (_, _) =>
        {
            _hintTimer.Stop();
            _vm.PropertyChanged -= OnHintVmPropertyChanged;
        };
        ApplyHintSetting();
    }

    private void OnHintVmPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MainViewModel.ShowShortcutHints) or nameof(MainViewModel.HasTabs)) ApplyHintSetting();
    }

    private void ApplyHintSetting()
    {
        // The line under the names keeps its place in the layout while hints are on, so it is known whether there is room.
        ShortcutHint.IsVisible = HintsOn && _vm.HasTabs;
        if (HintsOn)
        {
            ShowHint(DateTime.UtcNow);
            _hintTimer?.Start();
            return;
        }
        _hintTimer?.Stop();
        foreach (var line in HintLines) { line.Stop(); line.Text = ""; line.IsVisible = false; }
    }

    /// <summary>The timer's tick (tests call it): nothing happens while the user cannot see the window.</summary>
    internal void HintTick(DateTime now)
    {
        if (!HintsOn || !(HintsVisible ?? ProbeVisible)()) return;
        ShowHint(now);
    }

    /// <summary>The page that shows and the hints that work on it; none on an empty start page, whose buttons say what to do.</summary>
    private (string Page, IReadOnlyList<ShortcutHint> Hints) HintPage() =>
        TerminalPage.IsVisible ? ("terminal", ShortcutHints.TerminalPage(TerminalPage.EffectiveLayout.IsMulti, TerminalPage.IsPaneMaximized, IsFullScreen))
        : UsageDetail.IsVisible ? ("usage", ShortcutHints.DetailPage(IsFullScreen))
        : AccountStatisticsPage.IsVisible ? ("statistics", ShortcutHints.DetailPage(IsFullScreen))
        : MainPage.IsVisible && _vm.HasTabs ? ("start", ShortcutHints.StartPage(_vm.Tabs.Any(t => t.HasOpenTerminal), IsFullScreen))
        : ("", []);

    private void ShowHint(DateTime now)
    {
        var (page, hints) = HintPage();
        var sweep = hints.Count > 0 && _hints.Step(page, hints, now);
        PlaceHint();
        if (sweep && TabViewModel.SpinAnimates) HintText?.Sweep();
    }

    /// <summary>Screenshots and tests: the page's hint with <paramref name="id"/>, else its first, with the colours <paramref name="phase"/> across it.</summary>
    internal void ShowSampleHint(string? id, double phase = ShimmerText.Rest)
    {
        var (page, hints) = HintPage();
        if (hints.Count == 0) return;
        _hints.Force(page, hints.FirstOrDefault(h => h.Id == id) ?? hints[0], DateTime.UtcNow);
        PlaceHint();
        if (HintText is { } line) line.Phase = phase;
    }

    private void PlaceHint()
    {
        if (!HintsOn) return;
        var (page, hints) = HintPage();
        var hint = _hints.Current is { } current && hints.Contains(current) ? current : null;
        var text = hint?.Text ?? "";
        var start = page == "start" ? hint : null;
        Show(ShortcutHint, start == ShortcutHints.Consoles ? text : "");
        var header = start is not null && start != ShortcutHints.Consoles && start != ShortcutHints.Zoom;
        var inHeader = Beside(HeaderHintLayer, HeaderHint, header ? text : "", MainFullScreenButton.IsVisible ? MainFullScreenButton : SettingsButton);
        Show(FooterHint, start == ShortcutHints.Zoom || start == ShortcutHints.Consoles && !ListDock.HintShown || header && !inHeader ? text : "");
        FooterHint.IsVisible = FooterHint.Text is { Length: > 0 };
        foreach (var (name, view) in new (string, (Canvas Layer, ShimmerText Line, Func<ShortcutHint?, Control> Near))[]
            { ("terminal", TerminalPage.Hint), ("usage", UsageDetail.Hint), ("statistics", AccountStatisticsPage.Hint) })
            Beside(view.Layer, view.Line, page == name ? text : "", view.Near(hint));
    }

    private static void Show(ShimmerText line, string text)
    {
        if (line.Text == text) return;
        line.Stop();
        line.Text = text;
    }

    /// <summary>Shows <paramref name="text"/> by <paramref name="near"/> or in the page's fixed place; returns whether it found room.</summary>
    private static bool Beside(Canvas layer, ShimmerText line, string text, Control near)
    {
        Show(line, text);
        if (text.Length > 0) return HintPlacer.Place(layer, line, near);
        line.IsVisible = false;
        return false;
    }
}
