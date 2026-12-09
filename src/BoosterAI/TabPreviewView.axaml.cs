using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;

namespace BoosterAI;

/// <summary>
/// A tab row's hover preview (#429), the content of the row's tooltip: while it is open it follows the tab's screen every
/// <see cref="TerminalThumbnail.Interval"/> through the tab's preview model (<see cref="TerminalThumbnail.ModelFor"/>) and draws it
/// scaled down, or says why there is nothing to see yet (starting, fetching the screen, no mirror, an empty screen). Closing it stops
/// the timer; the model stays with the tab for the next hover.
/// </summary>
public partial class TabPreviewView : UserControl
{
    private DispatcherTimer? _timer;
    private TerminalViewModel? _model;

    public TabPreviewView() => InitializeComponent();

    /// <summary>The text the preview shows instead of the screen (null: the screen), for tests.</summary>
    internal string? PlaceholderText => Placeholder.IsVisible ? Placeholder.Text : null;

    /// <summary>The screen's text as the preview shows it (also its accessible name), for tests.</summary>
    internal string ScreenText { get; private set; } = "";

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (DataContext is not TabViewModel tab) return;
        _model = TerminalThumbnail.ModelFor(tab);
        Canvas.RefreshPalette();
        Canvas.Model = _model;
        Refresh();
        _timer ??= new DispatcherTimer(TerminalThumbnail.Interval, DispatcherPriority.Background, (_, _) => Refresh());
        _timer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnDetachedFromVisualTree(e);
        _timer?.Stop();
        Canvas.Model = null;
        _model = null;
    }

    /// <summary>Plays what the tab wrote since the last look and shows the screen or the placeholder.</summary>
    internal void Refresh()
    {
        if (_model is not { } model) return;
        Canvas.Tick();
        var layout = Canvas.PreviewLayout();
        var placeholder = TerminalThumbnail.Placeholder(model, !layout.IsEmpty);
        Canvas.IsVisible = placeholder is null;
        Placeholder.IsVisible = placeholder is not null;
        Placeholder.Text = placeholder ?? "";
        ScreenText = placeholder is null ? TerminalThumbnail.Text(model.Emulator, layout) : "";
        AutomationProperties.SetName(Screen, placeholder ?? ScreenText);
    }
}
