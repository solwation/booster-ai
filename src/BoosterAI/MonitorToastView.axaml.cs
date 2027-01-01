using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace BoosterAI;

/// <summary>
/// AI monitoring's summary in the main status strip (#716) and in detached windows (#801). It binds to the <see cref="MainViewModel"/>,
/// which decides when it shows (<see cref="MainViewModel.ShowMonitorStrip"/>); the view reports the pointer over it, its × and a click on a flagged tab's row (#679).
/// </summary>
public sealed partial class MonitorToastView : UserControl
{
    /// <summary>Pan overflowing text and sparkle only with motion enabled, never in still screenshots.</summary>
    internal static bool Animate { get; set; } = Motion.Animate && !Screenshot.Active;

    // A detached window has its own pointer and no timed notice. Its details expand independently
    // of the main page and other windows, while the text, flags and actions share the same model.
    public static readonly StyledProperty<bool> ExpandedProperty = AvaloniaProperty.Register<MonitorToastView, bool>(nameof(Expanded));
    public static readonly StyledProperty<bool> CompactProperty = AvaloniaProperty.Register<MonitorToastView, bool>(nameof(Compact));
    public bool Expanded { get => GetValue(ExpandedProperty); set => SetValue(ExpandedProperty, value); }
    public bool Compact { get => GetValue(CompactProperty); set => SetValue(CompactProperty, value); }
    internal Avalonia.Controls.Primitives.ToggleButton? DetachedButton { get; set; }

    internal void Hover(bool over)
    {
        if (DetachedButton is null) { Model?.MonitorSummaryHover(over); return; }
        Expanded = IsVisible && (over || DetachedButton.IsChecked == true);
        Compact = !Expanded;
    }

    public MonitorToastView()
    {
        InitializeComponent();
        Card.PointerEntered += (_, _) =>
        {
            // #732: where the keyboard was before the pointer came, so a click on the speaker button can hand it back.
            _focusBeforePointer = TopLevel.GetTopLevel(this)?.FocusManager?.GetFocusedElement();
            Hover(true);
        };
        // #732: touch and pen have no hover; a tap on the star's line keeps its details (and the speaker button) open until collapsed.
        Card.AddHandler(PointerPressedEvent, OnCardPressed, RoutingStrategies.Tunnel, handledEventsToo: true);
        Card.PointerExited += (_, _) => Hover(false);
        Card.SizeChanged += (_, e) => Card.Classes.Set("narrow", DetachedButton is not null && e.NewSize.Width < 460);
        SummaryText.PropertyChanged += (_, e) =>
        {
            if (e.Property == TextBlock.TextProperty)
            {
                SummaryScroll.ScrollToHome();
                ResetPreview();
            }
        };
        PreviewText.RenderTransform = _offset;
        PreviewText.SizeChanged += (_, _) => ResetPreview();
        Preview.SizeChanged += (_, _) => ResetPreview();
        Preview.PropertyChanged += (_, e) =>
        {
            if (e.Property == IsVisibleProperty) ResetPreview();
        };
        _pan.Tick += (_, _) => AdvancePreview(Environment.TickCount64 - _started);
        _countdown.Tick += (_, _) => Model?.MonitorCountdownTick();

        if (Animate || (Motion.Animate && Screenshot.AnimTime.HasValue))
        {
            AnimationPace.Loop(SummarySparkle, "glimmer", Glimmer, () => Glimmer(0));
            void UpdateGlimmer(object? sender, AvaloniaPropertyChangedEventArgs e)
            {
                if (e.Property == IsVisibleProperty)
                    SummarySparkle.Classes.Set("glimmer", IsVisible && SummarySparkle.IsVisible);
            }
            PropertyChanged += UpdateGlimmer;
            SummarySparkle.PropertyChanged += UpdateGlimmer;
        }
    }

    // A soft flash travels diagonally across the star, followed by a quiet interval. Only opacity changes.
    private void Glimmer(double seconds)
    {
        double phase = seconds % 4;
        double Pulse(double peak, double radius) =>
            Math.Pow(Math.Cos(Math.Clamp((phase - peak) / radius, -1, 1) * Math.PI / 2), 2);
        BottomGlint.Opacity = 0.35 + 0.65 * Pulse(0.35, 0.35);
        StarLight.Opacity = 0.8 * Pulse(0.7, 0.6);
        TopGlint.Opacity = 0.55 + 0.45 * Pulse(1.05, 0.4);
    }

    // A one-second lead-in, then a single pass. Stop at the last word instead of looping.
    private readonly TranslateTransform _offset = new();
    private readonly DispatcherTimer _pan = new() { Interval = TimeSpan.FromMilliseconds(32) };
    private long _started;
    internal bool Panning => _pan.IsEnabled;

    private void ResetPreview()
    {
        _pan.Stop();
        _offset.X = 0;
        if (!IsVisible || !Preview.IsVisible || Preview.Bounds.Width <= 0) return;
        if (!Animate)
        {
            PreviewText.MaxWidth = Preview.Bounds.Width;
            PreviewText.TextTrimming = TextTrimming.CharacterEllipsis;
            return;
        }
        if (PreviewText.Bounds.Width <= Preview.Bounds.Width) return;
        _started = Environment.TickCount64;
        _pan.Start();
    }

    internal void AdvancePreview(long elapsed)
    {
        double overflow = Math.Max(0, PreviewText.Bounds.Width - Preview.Bounds.Width);
        var duration = MainViewModel.MonitorToastDuration(PreviewText.Text ?? "").TotalMilliseconds;
        double speed = Math.Max(0.06, overflow / (duration - 2500));
        _offset.X = -Math.Min(overflow, Math.Max(0, elapsed - 1000) * speed);
        if (-_offset.X >= overflow) _pan.Stop();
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
        ResetPreview();
        if (!IsVisible) { _countdown.Stop(); Hover(false); return; }
        SummaryScroll.ScrollToHome();
        Model?.MonitorCountdownTick();
        _countdown.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _countdown.Stop();
        _pan.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        ResetPreview();
        if (IsVisible) { Model?.MonitorCountdownTick(); _countdown.Start(); }
    }

    private void OnRefresh(object? sender, RoutedEventArgs e) => Model?.RefreshMonitor();

    private IInputElement? _focusBeforePointer;

    private void OnCardPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.Pointer.Type == PointerType.Mouse) return;
        if (e.Source is Visual source && source.FindAncestorOfType<Button>(includeSelf: true) is not null) return;
        if (DetachedButton is { } button) button.IsChecked = true;
        else if (Model is { TerminalSummaryMode: true, MonitorSummaryPinned: false } vm) vm.ShowMonitorSummary = true;
    }

    /// <summary>
    /// The speaker button (#732): mute read-aloud or turn it back on. A pointer click gives the keyboard back to where it was (the
    /// terminal), so the next Space goes to the agent and not to this button; keyboard focus stays for the next key.
    /// </summary>
    private void OnMute(object? sender, RoutedEventArgs e)
    {
        Model?.ToggleSpeechMute();
        if (MuteButton.Classes.Contains(":focus-visible") || !MuteButton.IsFocused) return;
        if (_focusBeforePointer is InputElement { IsEffectivelyVisible: true } before && !ReferenceEquals(before, MuteButton)) before.Focus();
    }

    internal Button Mute => MuteButton;

    /// <summary>Keyboard focus to the speaker button (#732), when the details show it.</summary>
    internal void FocusSpeakerButton()
    {
        if (MuteButton.IsEffectivelyVisible) MuteButton.Focus(NavigationMethod.Tab);
    }

    private void OnClose(object? sender, RoutedEventArgs e)
    {
        if (DetachedButton is { } button) { button.IsChecked = false; Hover(false); }
        else Model?.CloseMonitorSummary();
    }

    /// <summary>A row of the flagged tabs was clicked or pressed (#679); the window goes to that tab as the tab's AI badge does.</summary>
    internal event Action<TabViewModel>? TabChosen;

    private void OnRow(object? sender, RoutedEventArgs e)
    {
        // A row left over from a tab that has gone since (#679) does nothing.
        if (sender is Button { DataContext: MonitorFlagRow row } && DataContext is MainViewModel vm && vm.Tabs.Contains(row.Tab)) TabChosen?.Invoke(row.Tab);
    }

    internal ItemsControl Rows => FlagRows;
}
