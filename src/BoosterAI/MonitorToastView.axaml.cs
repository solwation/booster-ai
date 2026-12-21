using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Transformation;
using Avalonia.Threading;

namespace BoosterAI;

/// <summary>
/// AI monitoring's summary in a reserved row at the top of the main window (#714). It binds to the <see cref="MainViewModel"/>,
/// which decides when it shows (<see cref="MainViewModel.ShowMonitorSummary"/>); the view reports the pointer over it, its × and a click on a flagged tab's row (#679).
/// </summary>
public sealed partial class MonitorToastView : UserControl
{
    /// <summary>A short fade and rise as it appears, when the system allows animation; none in screenshots and tests.</summary>
    internal static bool Animate { get; set; } = Motion.Animate && !Screenshot.Active;

    public MonitorToastView()
    {
        InitializeComponent();
        Card.PointerEntered += (_, _) => Model?.MonitorSummaryHover(true);
        Card.PointerExited += (_, _) => Model?.MonitorSummaryHover(false);
        SummaryText.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBlock.TextProperty) SummaryScroll.ScrollToHome();
        };
        _countdown.Tick += (_, _) => Model?.MonitorCountdownTick();
    }

    // #708: the countdown's second tick; it runs only while the notice shows.
    private readonly DispatcherTimer _countdown = new() { Interval = TimeSpan.FromSeconds(1) };

    /// <summary>The countdown's timer runs (only while the notice shows).</summary>
    internal bool CountdownRunning => _countdown.IsEnabled;
    internal Button Refresh => RefreshButton;
    internal TextBlock Next => NextText;

    private MainViewModel? Model => DataContext as MainViewModel;

    internal TextBlock Summary => SummaryText;
    internal Button Close => CloseButton;
    internal Border Frame => Card;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != IsVisibleProperty) return;
        if (!IsVisible) { _countdown.Stop(); Model?.MonitorSummaryHover(false); return; }
        SummaryScroll.ScrollToHome();
        Model?.MonitorCountdownTick();
        _countdown.Start();
        if (!Animate) return;
        Card.Transitions = null;
        Card.Opacity = 0;
        Card.RenderTransform = TransformOperations.Parse("translateY(8px)");
        Card.Transitions =
        [
            new DoubleTransition { Property = OpacityProperty, Duration = TimeSpan.FromMilliseconds(180), Easing = new CubicEaseOut() },
            new TransformOperationsTransition { Property = RenderTransformProperty, Duration = TimeSpan.FromMilliseconds(180), Easing = new CubicEaseOut() },
        ];
        Dispatcher.UIThread.Post(() =>
        {
            Card.Opacity = 1;
            Card.RenderTransform = TransformOperations.Parse("none");
        }, DispatcherPriority.Background);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _countdown.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        if (IsVisible) { Model?.MonitorCountdownTick(); _countdown.Start(); }
    }

    private void OnRefresh(object? sender, RoutedEventArgs e) => Model?.RefreshMonitor();

    private void OnClose(object? sender, RoutedEventArgs e) => Model?.CloseMonitorSummary();

    /// <summary>A row of the flagged tabs was clicked or pressed (#679); the window goes to that tab as the tab's AI badge does.</summary>
    internal event Action<TabViewModel>? TabChosen;

    private void OnRow(object? sender, RoutedEventArgs e)
    {
        // A row left over from a tab that has gone since (#679) does nothing.
        if (sender is Button { DataContext: MonitorFlagRow row } && DataContext is MainViewModel vm && vm.Tabs.Contains(row.Tab)) TabChosen?.Invoke(row.Tab);
    }

    internal ItemsControl Rows => FlagRows;
}
