using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;

namespace BoosterAI;

public partial class AccountStatisticsView : UserControl
{
    public AccountStatisticsView()
    {
        ChartTimeLink.Enable(this);
        InitializeComponent();
        DataContextChanged += (_, _) => TokenLinesMode.IsChecked = true;
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Bubble);
    }

    /// <summary>#537: the shortcut hint's line in the header and the button each hint is about.</summary>
    internal (Canvas Layer, ShimmerText Line, Func<ShortcutHint?, Control> Near) Hint =>
        (HintLayer, HintLine, hint => hint == ShortcutHints.Back || !FullScreenButton.IsVisible ? BackButton : FullScreenButton);

    internal event Action? BackRequested;
    internal event Action? FullScreenRequested;

    internal void FocusBack(NavigationMethod method) => BackButton.Focus(method);

    internal void SetFullScreenState(bool full, bool show)
    {
        FullScreenButton.IsVisible = show;
        MainWindow.ApplyFullScreenButtonLook(FullScreenButton, FullScreenIconPath, full);
    }

    private void OnBack(object? sender, RoutedEventArgs e) => BackRequested?.Invoke();
    private void OnFullScreen(object? sender, RoutedEventArgs e) => FullScreenRequested?.Invoke();

    private async void OnRefresh(object? sender, RoutedEventArgs e)
    {
        if (DataContext is AccountStatisticsViewModel model) await model.RefreshAsync();
    }

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Handled || !UsageDetailView.ClosesOn(e.Key, e.KeyModifiers, e.Source)) return;
        e.Handled = true;
        BackRequested?.Invoke();
    }

    /// <summary>#666: AI monitoring's summary line; MainWindow gives it the MainViewModel.</summary>
    internal MonitorSummaryView Monitor => MonitorLine;
}
