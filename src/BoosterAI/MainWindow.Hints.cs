using System.ComponentModel;
using Avalonia.Threading;

namespace BoosterAI;

/// <summary>
/// The start page's keyboard shortcut hint (#533) under the tabs' names. It uses only space the list and the model gauges leave free
/// (<see cref="GaugeDock"/>); while there is none it shows in the footer beside the version. Nothing moves or is counted while the window is hidden or another page shows.
/// </summary>
public partial class MainWindow
{
    internal static readonly TimeSpan HintPace = TimeSpan.FromSeconds(2);
    private readonly ShortcutHints _hints = new();
    private DispatcherTimer? _hintTimer;

    /// <summary>Whether the user can see the window; tests replace it, since a headless window has no handle for Windows to look at.</summary>
    internal Func<bool>? HintsVisible { get; set; }

    /// <summary>The line in use: under the names, or in the footer.</summary>
    internal ShimmerText HintText => FooterHint.IsVisible ? FooterHint : ShortcutHint;

    private void SetUpHints()
    {
        _hintTimer = new DispatcherTimer(HintPace, DispatcherPriority.Background, (_, _) => HintTick(DateTime.UtcNow));
        _vm.PropertyChanged += OnHintVmPropertyChanged;
        ListDock.HintShownChanged += () => Dispatcher.UIThread.Post(PlaceHint);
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
        var on = _vm.ShowShortcutHints && _vm.HasTabs;
        ShortcutHint.IsVisible = on;
        PlaceHint();
        if (!on)
        {
            _hintTimer?.Stop();
            ShortcutHint.Stop();
            FooterHint.Stop();
            return;
        }
        ShowHint(DateTime.UtcNow);
        _hintTimer?.Start();
    }

    /// <summary>The timer's tick (tests call it): nothing happens while the user cannot see the page.</summary>
    internal void HintTick(DateTime now)
    {
        if (!ShortcutHint.IsVisible || !MainPage.IsVisible || !(HintsVisible ?? ProbeVisible)()) return;
        ShowHint(now);
    }

    private void PlaceHint() => FooterHint.IsVisible = ShortcutHint.IsVisible && !ListDock.HintShown;

    private void ShowHint(DateTime now)
    {
        var sweep = _hints.Step(_vm.Tabs.Any(t => t.HasOpenTerminal), now);
        ShortcutHint.Text = FooterHint.Text = _hints.Current?.Text;
        if (sweep && TabViewModel.SpinAnimates) HintText.Sweep();
    }
}
