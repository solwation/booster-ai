using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;

namespace BoosterAI;

/// <summary>
/// The embedded terminal view (#367) inside the main window. Its timer (about 30 times a second while it shows) plays the mirror
/// and, while the view owns the CLI's size, sends the size that fits whenever the view's size changed. It raises
/// <see cref="BackRequested"/> for Tillbaka and Ctrl+Shift+W (Esc goes to the agent), <see cref="SwitchRequested"/> for another tab
/// from the switcher and <see cref="OpenInTerminalRequested"/> for a tab without a mirror.
/// </summary>
public partial class TerminalView : UserControl
{
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromMilliseconds(33) };
    private bool _switching;
    private Size _sized;

    public TerminalView()
    {
        InitializeComponent();
        _timer.Tick += (_, _) => Tick();
        Canvas.CloseRequested += () => BackRequested?.Invoke();
        ActualThemeVariantChanged += (_, _) => Canvas.RefreshPalette();
    }

    internal event Action? BackRequested;
    internal event Action<TabViewModel>? SwitchRequested;
    internal event Action<TabViewModel>? OpenInTerminalRequested;

    internal TerminalCanvas TerminalCanvas => Canvas;

    /// <summary>Shows <paramref name="model"/> with <paramref name="tabs"/> in the switcher; null stops the view.</summary>
    internal void Show(TerminalViewModel? model, IReadOnlyList<TabViewModel> tabs)
    {
        DataContext = model;
        Canvas.Model = model;
        _switching = true;
        TabSwitch.ItemsSource = tabs;
        TabSwitch.SelectedItem = model?.Tab;
        _switching = false;
        _sized = default;
        if (model is null) { _timer.Stop(); return; }
        AutomationProperties.SetName(Canvas, Loc.Format("terminal.name", model.Title));
        Canvas.RefreshPalette();
        _timer.Start();
        Tick();
    }

    /// <summary>One step of the view's timer: the size while the view owns it, then the mirror (tests call it directly).</summary>
    internal void Tick()
    {
        if (DataContext is not TerminalViewModel model) return;
        if (model.OwnsSize && Canvas.Bounds.Size is { Width: > 0, Height: > 0 } size && size != _sized)
        {
            _sized = size;
            var (cols, rows) = Canvas.GridSize(size);
            model.ViewSize(cols, rows);
        }
        Canvas.Tick();
    }

    /// <summary>The view owns the size again (WSL hidden): the next tick sends the size that fits.</summary>
    internal void ResendSize() => _sized = default;

    private void OnBack(object? sender, RoutedEventArgs e) => BackRequested?.Invoke();

    private void OnSwitch(object? sender, SelectionChangedEventArgs e)
    {
        if (_switching || TabSwitch.SelectedItem is not TabViewModel tab || tab == (DataContext as TerminalViewModel)?.Tab) return;
        SwitchRequested?.Invoke(tab);
    }

    private void OnOpenInTerminal(object? sender, RoutedEventArgs e)
    {
        if ((DataContext as TerminalViewModel)?.Tab is { } tab) OpenInTerminalRequested?.Invoke(tab);
    }

    /// <summary>The keyboard goes to the terminal when the view opens; the back button can still be reached with the mouse.</summary>
    internal void FocusTerminal() => Canvas.Focus(NavigationMethod.Pointer);
}
