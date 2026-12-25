using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace BoosterAI;

/// <summary>
/// The app-wide window zoom (#304): the user's own level (the saved <see cref="AppConfig.MainZoomPercent"/>) and the automatic
/// setting (<see cref="AppConfig.MainZoomAuto"/>), which every <see cref="ZoomableWindow"/> follows live. The main view model owns
/// it: it pushes each change here and applies the zoom keys pressed in any window, so there is one saved level for all windows.
/// Each window multiplies the level by its own screen's factor (#301).
/// </summary>
public sealed class WindowZoomState
{
    /// <summary>
    /// The running app's state, which the dialogs follow unless given another; the app and <c>--screenshot</c> set it to the main
    /// view model's. Until then the level is 100 % and the zoom keys do nothing.
    /// </summary>
    public static WindowZoomState App { get; set; } = new(null);

    private readonly Func<ZoomKey, bool>? _apply;

    /// <param name="apply">Applies a zoom key to the saved level (the owner's job, which then calls <see cref="Update"/>); null ignores keys.</param>
    public WindowZoomState(Func<ZoomKey, bool>? apply, int percent = MainZoom.Default, bool auto = true)
    {
        _apply = apply;
        Percent = MainZoom.Normalize(percent);
        Auto = auto;
    }

    /// <summary>The user's own level, one of <see cref="MainZoom.Steps"/>.</summary>
    public int Percent { get; private set; }

    /// <summary>Whether each window adjusts the level to its screen (#301).</summary>
    public bool Auto { get; private set; }

    /// <summary>Raised when <see cref="Percent"/> or <see cref="Auto"/> changes.</summary>
    public event EventHandler? Changed;

    public void Update(int percent, bool auto)
    {
        percent = MainZoom.Normalize(percent);
        if (percent == Percent && auto == Auto) return;
        Percent = percent;
        Auto = auto;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Applies Ctrl+Plus/Minus/0 from any window; true when it was a zoom key the owner took (even at a limit).</summary>
    public bool Apply(ZoomKey key) => key != ZoomKey.None && _apply?.Invoke(key) == true;

    /// <summary>The level a window on a screen with <paramref name="screenFactor"/> shows (<see cref="MainZoom.Effective"/>).</summary>
    public int EffectivePercent(double screenFactor) => MainZoom.Effective(Percent, Auto ? screenFactor : 1);
}

/// <summary>
/// A window whose whole content follows the window zoom (#298, #304): the content set in XAML or code is wrapped in a
/// ScrollViewer, a LayoutTransformControl that scales it, and a root laid out at the visible size divided by the zoom (never
/// below the window's 100 % minimum size), so text, icons and layout grow together and anything that does not fit scrolls
/// instead of being clipped. A size-to-content direction stays automatic. Ctrl+Plus/Minus/0 in the window change the one saved
/// level (<see cref="WindowZoomState"/>), and every open window follows. The automatic factor (#301) is this window's own,
/// from the screen it is on. A dialog's start and minimum size are its XAML sizes times the zoom, within the screen's working
/// area, so it does not open clipped; the main window keeps its remembered size instead (<see cref="ScalesWindowSize"/>).
/// Popups (menus, flyouts, dropdowns, tooltips, the status popup) are separate top levels outside this wrapper; they follow the
/// same zoom through <see cref="PopupZoom"/> (#588), which scales each popup root to its window's <see cref="ZoomScale"/>.
/// </summary>
public class ZoomableWindow : Window
{
    private readonly DockPanel _shell;
    private readonly ScrollViewer _scroll;
    private readonly LayoutTransformControl _host;
    private readonly Border _root;
    private readonly TextBlock _zoomText = new() { Classes = { "title" } };
    private readonly Border _zoomBadge;
    private readonly DispatcherTimer _hideZoom = new() { Interval = TimeSpan.FromMilliseconds(1100) };
    private IPointer? _firstTouch, _secondTouch;
    private Point _firstPosition, _secondPosition;
    private double _initialDistance;
    private int _pinchStart;
    private double _wheelDelta;
    private Control? _topChrome;
    private bool _wrapping;
    private bool _opening;
    private WindowZoomState? _following;
    private Size _baseSize = new(double.NaN, double.NaN);
    private Size _baseMin;
    private bool _baseCaptured;

    static ZoomableWindow() => PopupZoom.Install();

    public ZoomableWindow()
    {
        _root = new Border { Name = "ZoomRoot" };
        _host = new LayoutTransformControl
        {
            Name = "ZoomHost", HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top, Child = _root,
        };
        _scroll = new ScrollViewer
        {
            Name = "ZoomScroll", HorizontalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto,
            VerticalScrollBarVisibility = Avalonia.Controls.Primitives.ScrollBarVisibility.Auto, Content = _host,
        };
        _shell = new DockPanel { Name = "ZoomShell", LastChildFill = true };
        // #730: float over the visible viewport, independent of the content's scale and scroll position.
        _zoomBadge = new Border
        {
            Name = "ZoomBadge", Classes = { "callout", "zoom-badge" }, Child = _zoomText,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            IsVisible = false, IsHitTestVisible = false,
        };
        _shell.Children.Add(new Panel { Children = { _scroll, _zoomBadge } });
        _hideZoom.Tick += (_, _) => HideZoomBadge();
        _scroll.SizeChanged += (_, e) => ApplyZoomLayout(e.NewSize);
        // Tunnel so Ctrl+Plus/Minus/0 zoom (and F11 fullscreen in MainWindow, #404) run before focused controls (such as TerminalCanvas) see them (#403).
        AddHandler(KeyDownEvent, OnZoomKeyDown, RoutingStrategies.Tunnel);
        AddHandler(WindowOpenedEvent, (_, _) => OnOpening());
        AddHandler(PointerWheelChangedEvent, OnZoomWheel, RoutingStrategies.Tunnel);
        // The terminal captures the first touch for selection. Observe both touches in the tunnel
        // before a child handles them, and take over only once a second finger goes down.
        AddHandler(PointerPressedEvent, OnTouchDown, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnTouchMove, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnTouchUp, RoutingStrategies.Tunnel);
        Closed += (_, _) => { EndPinch(); HideZoomBadge(); Follow(null); };
        ComboBoxWheel.Install(this);
        TrackScreenFactor();
    }

    /// <summary>The zoom this window follows; null means <see cref="WindowZoomState.App"/>. Set it before the window opens.</summary>
    public WindowZoomState? ZoomState { get; set; }

    protected WindowZoomState Zoom => ZoomState ?? WindowZoomState.App;

    /// <summary>The automatic factor of the screen this window is on (#301): below 1 on a screen sparser than the densest one.</summary>
    public double ScreenZoomFactor { get; private set; } = 1;

    /// <summary>The scale the content is drawn at now; popups opened from this window take it too (<see cref="PopupZoom"/>).</summary>
    public double ZoomScale { get; private set; } = 1;

    /// <summary>Raised after <see cref="ZoomScale"/> changed, so open popups follow (#588).</summary>
    public event EventHandler? ZoomScaleChanged;

    /// <summary>The content as set in XAML or code, inside the zoom wrapper.</summary>
    public Control? ZoomContent => _root.Child;

    /// <summary>Tests: the screen factor this window reads instead of its real screen's.</summary>
    internal Func<double>? ScreenFactorSource { get; set; }

    /// <summary>Screenshots render headless at factor 1, whatever screens the machine has (#301).</summary>
    private bool ReadsScreenFactor => ScreenFactorSource is not null || !Screenshot.Active;

    /// <summary>Whether the start and minimum size follow the zoom; the main window keeps its own size (#298).</summary>
    protected virtual bool ScalesWindowSize => true;

    /// <summary>The width the content is laid out at: the window's own width at 100 %, more when zoomed out, less when zoomed in.</summary>
    protected double ZoomLayoutWidth => double.IsNaN(_root.Width) ? Bounds.Width : _root.Width;

    /// <summary>The size the content is laid out at before scaling (logical pixels inside the zoom wrapper).</summary>
    internal Size ZoomLayoutSize => new(
        double.IsNaN(_root.Width) ? Bounds.Width : _root.Width,
        double.IsNaN(_root.Height) ? Bounds.Height : _root.Height);

    /// <summary>The scale to draw at; the main window takes its view model's.</summary>
    protected virtual double ComputeZoomScale() => Zoom.EffectivePercent(ScreenZoomFactor) / 100.0;

    /// <summary>Called when this window's screen factor changes.</summary>
    protected virtual void OnScreenZoomFactorChanged() { }

    /// <summary>Called after the content's layout size was set.</summary>
    protected virtual void OnZoomLayout() { }

    /// <summary>The 100 % minimum size used when laying out the zoomed content; subclasses with unscaled chrome can keep the content minimum separate from the outer window minimum.</summary>
    protected virtual Size MinimumContentSize => ScalesWindowSize && _baseCaptured ? _baseMin : new Size(MinWidth, MinHeight);

    /// <summary>Places an unscaled chrome strip (such as the Windows extended title bar, #404) above the zoomed content.</summary>
    protected void SetTopChrome(Control? chrome)
    {
        if (ReferenceEquals(_topChrome, chrome)) return;
        if (_topChrome is not null) _shell.Children.Remove(_topChrome);
        _topChrome = chrome;
        if (chrome is not null)
        {
            DockPanel.SetDock(chrome, Dock.Top);
            _shell.Children.Insert(0, chrome);
        }
    }

    /// <summary>Sets the margin around the unscaled shell (used on Windows for <see cref="Window.OffScreenMargin"/> when maximized with extended chrome, #404).</summary>
    protected void SetShellMargin(Thickness margin) => _shell.Margin = margin;

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != ContentProperty || _wrapping || ReferenceEquals(change.NewValue, _shell)) return;
        _wrapping = true;
        try
        {
            // The new content leaves the window before it enters the wrapper: a control has one logical parent.
            Content = _shell;
            _root.Child = change.NewValue as Control ?? (change.NewValue is null ? null : new ContentControl { Content = change.NewValue });
        }
        finally { _wrapping = false; }
    }

    /// <summary>
    /// Raised at the start of Show/ShowDialog, before the window is measured, sized and placed: the zoom and the start size are
    /// set here so the first layout already has them. The screen is the active window's (the owner, for a dialog) until the window
    /// has opened and knows its own.
    /// </summary>
    private void OnOpening()
    {
        _opening = true;
        try
        {
            Follow(Zoom);
            if (!_baseCaptured)
            {
                _baseCaptured = true;
                _baseSize = new Size(Width, Height);
                _baseMin = new Size(MinWidth, MinHeight);
            }
            if (ReadsScreenFactor) SetScreenFactor(ReadScreenFactor(OpeningScreenWindow()), apply: false);
            ApplyZoom(start: true);
        }
        finally { _opening = false; }
    }

    private void Follow(WindowZoomState? state)
    {
        if (ReferenceEquals(state, _following)) return;
        if (_following is not null) _following.Changed -= OnZoomStateChanged;
        _following = state;
        if (state is not null) state.Changed += OnZoomStateChanged;
    }

    private void OnZoomStateChanged(object? sender, EventArgs e) => ApplyZoom();

    /// <summary>Applies the current zoom: the scale, a dialog's minimum size (and its size where it is fixed), and the layout size.</summary>
    protected void ApplyZoom() => ApplyZoom(start: false);

    private void ApplyZoom(bool start)
    {
        var scale = ComputeZoomScale();
        var changed = scale != ZoomScale;
        ZoomScale = scale;
        if (_host.LayoutTransform is not ScaleTransform { ScaleX: var x, ScaleY: var y } || x != scale || y != scale)
            _host.LayoutTransform = new ScaleTransform(scale, scale);
        if (ScalesWindowSize && _baseCaptured) ScaleWindowSize(scale, start);
        var chromeHeight = _topChrome is { IsVisible: true } c
            ? (c.Bounds.Height > 0 ? c.Bounds.Height : double.IsNaN(c.Height) ? 0 : c.Height) : 0;
        var viewport = _scroll.Bounds.Size;
        ApplyZoomLayout(start || viewport.Width <= 0 ? new Size(Width, Math.Max(0, Height - chromeHeight)) : viewport);
        if (changed) ZoomScaleChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// A dialog's minimum size is its 100 % minimum times the zoom; its start size, and later the size of a fixed-size dialog,
    /// its 100 % size times the zoom. Both stay within the screen's working area; a size-to-content direction is left to the
    /// window, which the platform already keeps within the working area. A resizable dialog keeps the size it has when the
    /// zoom changes while it is open, as the main window does, growing only to a larger minimum.
    /// </summary>
    private void ScaleWindowSize(double scale, bool start)
    {
        var work = WorkingArea(start ? OpeningScreenWindow() : this);
        var size = WindowSizes.Scaled(_baseSize, _baseMin, scale, work);
        MinWidth = size.MinWidth;
        MinHeight = size.MinHeight;
        var resize = start || !CanResize;
        if (!SizeToContent.HasFlag(SizeToContent.Width) && !double.IsNaN(size.Width) && (resize || Width < size.MinWidth))
            Width = resize ? size.Width : size.MinWidth;
        if (!SizeToContent.HasFlag(SizeToContent.Height) && !double.IsNaN(size.Height) && (resize || Height < size.MinHeight))
            Height = resize ? size.Height : size.MinHeight;
    }

    /// <summary>
    /// The content is laid out at the visible size divided by the zoom, at least the 100 % minimum size; a size-to-content
    /// direction stays automatic, so the window takes the scaled content's size there.
    /// </summary>
    private void ApplyZoomLayout(Size viewport)
    {
        var minimum = MinimumContentSize;
        _root.Width = SizeToContent.HasFlag(SizeToContent.Width) ? double.NaN
            : viewport.Width > 0 ? MainZoom.LayoutLength(viewport.Width, ZoomScale, minimum.Width) : _root.Width;
        _root.Height = SizeToContent.HasFlag(SizeToContent.Height) ? double.NaN
            : viewport.Height > 0 ? MainZoom.LayoutLength(viewport.Height, ZoomScale, minimum.Height) : _root.Height;
        OnZoomLayout();
    }

    private void OnZoomKeyDown(object? sender, KeyEventArgs e) => TryHandleWindowKey(e);

    /// <summary>Handles window-level shortcuts (Ctrl+Plus/Minus/0 zoom, #403; overridden by <see cref="MainWindow"/> for F11 fullscreen, #404).</summary>
    internal virtual bool TryHandleWindowKey(KeyEventArgs e) => TryHandleZoomKey(e);

    /// <summary>Applies Ctrl+Plus/Minus/0 to this window's zoom state if <paramref name="e"/> is an unhandled zoom key (#403).</summary>
    internal bool TryHandleZoomKey(KeyEventArgs e)
    {
        if (e.Handled || !Zoom.Apply(MainZoom.Command(e.Key, e.KeyModifiers, e.KeySymbol))) return false;
        ShowZoomBadge();
        e.Handled = true;
        return true;
    }

    private void OnZoomWheel(object? sender, PointerWheelEventArgs e)
    {
        if (e.Handled || e.KeyModifiers != KeyModifiers.Control || e.Delta.Y == 0) return;
        // A precision wheel may send a notch in fractions. Reversing direction starts a new notch.
        if (Math.Sign(_wheelDelta) != Math.Sign(e.Delta.Y)) _wheelDelta = 0;
        _wheelDelta += e.Delta.Y;
        if (Math.Abs(_wheelDelta) >= 1)
        {
            if (!Zoom.Apply(_wheelDelta > 0 ? ZoomKey.In : ZoomKey.Out)) return;
            _wheelDelta %= 1;
        }
        ShowZoomBadge();
        e.Handled = true;
    }

    private void OnTouchDown(object? sender, PointerPressedEventArgs e)
    {
        if (e.Pointer.Type != PointerType.Touch || _secondTouch is not null) return;
        if (_firstTouch is null || e.Pointer.IsPrimary)
        {
            _firstTouch = e.Pointer;
            _firstPosition = e.GetPosition(this);
            return;
        }
        _secondTouch = e.Pointer;
        _secondPosition = e.GetPosition(this);
        _initialDistance = Math.Max(1, ((Vector)(_firstPosition - _secondPosition)).Length);
        _pinchStart = Zoom.Percent;
        _firstTouch.Capture(this);
        _secondTouch.Capture(this);
        e.Handled = true;
    }

    private void OnTouchMove(object? sender, PointerEventArgs e)
    {
        if (e.Pointer == _firstTouch) _firstPosition = e.GetPosition(this);
        else if (e.Pointer == _secondTouch) _secondPosition = e.GetPosition(this);
        else return;
        if (_secondTouch is null) return;
        // Use the unscaled window coordinates throughout the gesture so resizing the content
        // cannot feed back into the distance. Repeated moves are relative to the same start.
        var ratio = ((Vector)(_firstPosition - _secondPosition)).Length / _initialDistance;
        var target = MainZoom.Normalize((int)Math.Clamp(Math.Round(_pinchStart * ratio), MainZoom.Min, MainZoom.Max));
        while (Zoom.Percent != target)
        {
            var before = Zoom.Percent;
            if (!Zoom.Apply(target > before ? ZoomKey.In : ZoomKey.Out) || Zoom.Percent == before) break;
        }
        ShowZoomBadge();
        e.Handled = true;
    }

    private void OnTouchUp(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _firstTouch && e.Pointer != _secondTouch) return;
        if (_secondTouch is not null) e.Handled = true;
        EndPinch();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (e.Source == this && (e.Pointer == _firstTouch || e.Pointer == _secondTouch)) EndPinch();
    }

    private void EndPinch()
    {
        var (first, second) = (_firstTouch, _secondTouch);
        _firstTouch = _secondTouch = null;
        if (first?.Captured == this) first.Capture(null);
        if (second?.Captured == this) second.Capture(null);
    }

    internal bool ZoomBadgeTimerRunning => _hideZoom.IsEnabled;

    internal void ShowZoomBadge(bool forScreenshot = false)
    {
        _zoomText.Text = Loc.Format("zoom.percent", (int)Math.Round(ZoomScale * 100));
        _zoomBadge.IsVisible = true;
        _hideZoom.Stop();
        if (!forScreenshot) _hideZoom.Start();
    }

    internal void HideZoomBadge()
    {
        _hideZoom.Stop();
        _zoomBadge.IsVisible = false;
        _wheelDelta = 0;
    }

    /// <summary>
    /// Forwards window-level shortcuts (Ctrl+Plus/Minus/0 zoom, #403, and F11 fullscreen, #404) from a popup (such as a Flyout,
    /// whose <c>PopupRoot</c> is a separate top level outside this window's visual tree) to <paramref name="owner"/>.
    /// </summary>
    internal static void ForwardZoomKeys(InputElement popupContent, Func<ZoomableWindow?> owner) =>
        popupContent.AddHandler(KeyDownEvent, (_, e) => owner()?.TryHandleWindowKey(e), RoutingStrategies.Tunnel);

    /// <summary>
    /// The automatic window zoom (#301), per window (#304): recomputes this window's screen factor when it opens, moves (onto
    /// another screen), changes scaling, and when screens are connected, removed or rescaled. Nothing changes unless the factor does.
    /// </summary>
    private void TrackScreenFactor()
    {
        void Update()
        {
            if (WindowState == WindowState.Minimized || !ReadsScreenFactor) return;
            SetScreenFactor(ReadScreenFactor(this), apply: true);
        }
        void OnScreensChanged(object? sender, EventArgs e) => Dispatcher.UIThread.Post(Update);
        Opened += (_, _) => Update();
        PositionChanged += (_, _) => Update();
        ScalingChanged += (_, _) => Update();
        PropertyChanged += (_, e) => { if (e.Property == WindowStateProperty) Update(); };
        Screens.Changed += OnScreensChanged;
        Closed += (_, _) => Screens.Changed -= OnScreensChanged;
    }

    private void SetScreenFactor(double factor, bool apply)
    {
        factor = factor is > 0 and < 1 ? factor : 1;
        if (factor == ScreenZoomFactor) return;
        ScreenZoomFactor = factor;
        OnScreenZoomFactorChanged();
        if (apply && !_opening) ApplyZoom();
    }

    private double ReadScreenFactor(Window window)
    {
        if (ScreenFactorSource is { } source) return source();
        try { return ScreenDensity.Factor(window.Screens.ScreenFromWindow(window), window.Screens.All); }
        catch (Exception) { return 1; }
    }

    /// <summary>The window whose screen a dialog opens on: the active one (its owner) or else the app's main window, else itself.</summary>
    private Window OpeningScreenWindow()
    {
        if (Avalonia.Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            return desktop.Windows.FirstOrDefault(w => w != this && w.IsActive) ?? desktop.MainWindow ?? this;
        return this;
    }

    /// <summary>The working area of <paramref name="window"/>'s screen in logical pixels, null when unknown.</summary>
    protected static Size? WorkingArea(Window window)
    {
        try
        {
            if ((window.Screens.ScreenFromWindow(window) ?? window.Screens.Primary) is not { } screen) return null;
            var scaling = screen.Scaling > 0 ? screen.Scaling : 1;
            return screen.WorkingArea.Width > 0 && screen.WorkingArea.Height > 0
                ? new Size(screen.WorkingArea.Width / scaling, screen.WorkingArea.Height / scaling) : null;
        }
        catch (Exception) { return null; }
    }
}

/// <summary>A dialog's size at a zoom (#304): its 100 % size and minimum times the zoom, within the working area.</summary>
public readonly record struct WindowSizes(double Width, double Height, double MinWidth, double MinHeight)
{
    /// <summary>
    /// The minimum is the 100 % minimum times <paramref name="scale"/>, the size the 100 % size times it (NaN stays NaN, an automatic
    /// size); neither larger than <paramref name="workingArea"/> when known, and the size never below the minimum.
    /// </summary>
    public static WindowSizes Scaled(Size size, Size minimum, double scale, Size? workingArea)
    {
        static double Cap(double length, double? limit) => limit is > 0 ? Math.Min(length, limit.Value) : length;
        var minWidth = Cap(minimum.Width * scale, workingArea?.Width);
        var minHeight = Cap(minimum.Height * scale, workingArea?.Height);
        var width = double.IsNaN(size.Width) ? double.NaN : Math.Max(minWidth, Cap(size.Width * scale, workingArea?.Width));
        var height = double.IsNaN(size.Height) ? double.NaN : Math.Max(minHeight, Cap(size.Height * scale, workingArea?.Height));
        return new(width, height, minWidth, minHeight);
    }
}
