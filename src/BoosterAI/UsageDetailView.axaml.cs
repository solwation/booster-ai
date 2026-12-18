using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;

namespace BoosterAI;

/// <summary>
/// The usage detail view (#350) inside the main window. It raises <see cref="BackRequested"/> for Tillbaka, Esc and Backspace
/// (never for a Backspace typed in a text field: <see cref="ClosesOn"/>), and the status popup's actions for the window to run.
/// </summary>
public partial class UsageDetailView : UserControl
{
    public UsageDetailView()
    {
        ChartTimeLink.Enable(this);
        InitializeComponent();
        AddHandler(KeyDownEvent, OnKey, RoutingStrategies.Bubble);
    }

    /// <summary>#537: the shortcut hint's line in the header and the button each hint is about.</summary>
    internal (Canvas Layer, ShimmerText Line, Func<ShortcutHint?, Control> Near) Hint =>
        (HintLayer, HintLine, hint => hint == ShortcutHints.Back || !FullScreenButton.IsVisible ? BackButton : FullScreenButton);

    internal event Action? BackRequested;
    internal event Action? FullScreenRequested;
    internal event Action? RestartRequested;
    internal event Action? UseResetRequested;

    /// <summary>
    /// Esc, or Backspace outside a text field, closes the view. Without modifiers only: Alt+Backspace and the like stay with
    /// whatever has the focus.
    /// </summary>
    internal static bool ClosesOn(Key key, KeyModifiers modifiers, object? source) =>
        modifiers == KeyModifiers.None && (key == Key.Escape || key == Key.Back && !InTextField(source));

    private static bool InTextField(object? source) =>
        source is TextBox || source is Visual v && v.GetVisualAncestors().OfType<TextBox>().Any();

    private void OnKey(object? sender, KeyEventArgs e)
    {
        if (e.Handled || !ClosesOn(e.Key, e.KeyModifiers, e.Source)) return;
        e.Handled = true;
        BackRequested?.Invoke();
    }

    private async void OnRefreshTokens(object? sender, RoutedEventArgs e)
    {
        if (DataContext is UsageDetailViewModel model) await model.RefreshTokensAsync();
    }

    private void OnBack(object? sender, RoutedEventArgs e) => BackRequested?.Invoke();

    private void OnFullScreen(object? sender, RoutedEventArgs e) => FullScreenRequested?.Invoke();

    /// <summary>Updates the header's fullscreen toggle button visibility, glyph, tooltip and accessible name (#404).</summary>
    internal void SetFullScreenState(bool isFullScreen, bool showButton)
    {
        FullScreenButton.IsVisible = showButton;
        MainWindow.ApplyFullScreenButtonLook(FullScreenButton, FullScreenIconPath, isFullScreen);
    }

    private void OnRestart(object? sender, RoutedEventArgs e)
    {
        if (DataContext is UsageDetailViewModel { CanRestart: true }) RestartRequested?.Invoke();
    }

    private void OnUseReset(object? sender, RoutedEventArgs e)
    {
        if (DataContext is UsageDetailViewModel { CanUseReset: true }) UseResetRequested?.Invoke();
    }

    /// <summary>
    /// The view opens with the focus on Tillbaka, so the keyboard starts at the top; its focus frame shows only when the keyboard
    /// opened the view (<paramref name="method"/> Tab), not after a click.
    /// </summary>
    internal void FocusBack(NavigationMethod method)
    {
        Scroll.Offset = default;
        BackButton.Focus(method == NavigationMethod.Tab ? NavigationMethod.Tab : NavigationMethod.Unspecified);
    }

    /// <summary>#482: Tillbaka's tooltip names where it goes: the terminal view when the page was opened over it, else the main page.</summary>
    internal void SetBackTarget(bool terminalView) =>
        ToolTip.SetTip(BackButton, Loc.Get(terminalView ? "usage.detail.back.terminal.tip" : "usage.detail.back.tip"));

    /// <summary>#666: AI monitoring's summary line; MainWindow gives it the MainViewModel.</summary>
    internal MonitorSummaryView Monitor => MonitorLine;
}
