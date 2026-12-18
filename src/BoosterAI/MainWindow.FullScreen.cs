using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using PathShape = Avalonia.Controls.Shapes.Path;

namespace BoosterAI;

/// <summary>
/// Borderless fullscreen mode (#404): F11 (unmodified) toggles <see cref="WindowState.FullScreen"/> from anywhere in the main
/// window and its popups, restoring the prior Normal or Maximized state without overwriting <see cref="MainWindowSize"/>.
/// On Windows, an unscaled 32 px extended title bar hosts a fullscreen icon button beside the native caption buttons while not
/// in fullscreen; in fullscreen (on every platform) and on Linux (where the OS title bar is not extended), the title bar is hidden
/// and each view's top-right header shows the toggle button instead.
/// </summary>
public partial class MainWindow
{
    internal const double TitleBarHeight = 32;
    internal const double WindowsCaptionButtonsWidth = 138;
    private const double BaseMinHeight = 380;

    private WindowState _stateBeforeFullScreen = WindowState.Normal;
    private bool _wasFullScreenBeforeMinimize;
    private bool _fakeTitleBar;
    private Grid? _titleBar;
    private Button? _titleBarFullScreenButton;
    private PathShape? _titleBarFullScreenIcon;
    private StackPanel? _fakeCaptionButtons;

    internal bool IsFullScreen => WindowState == WindowState.FullScreen;

    /// <summary>True when this window draws its own unscaled top title bar strip (Windows extended chrome or <c>--fake-titlebar</c>).</summary>
    internal bool HasCustomTitleBar => _fakeTitleBar || (OperatingSystem.IsWindows() && !Screenshot.Active && IsExtendedIntoWindowDecorations);

    internal Grid? CustomTitleBar => _titleBar;
    internal Button? TitleBarFullScreenButton => _titleBarFullScreenButton;
    internal Button MainFullScreenToggle => MainFullScreenButton;
    internal WindowState StateBeforeFullScreen => _stateBeforeFullScreen;

    protected override Size MinimumContentSize => new(MinWidth, BaseMinHeight);

    /// <summary>Unmodified F11 toggles borderless fullscreen; Shift/Ctrl/Alt+F11 stay available to the terminal agent.</summary>
    internal static bool IsFullScreenKey(Key key, KeyModifiers modifiers) =>
        key == Key.F11 && (modifiers & ~KeyModifiers.Meta) == KeyModifiers.None;

    internal override bool TryHandleWindowKey(KeyEventArgs e) =>
        base.TryHandleWindowKey(e) || TryHandleFullScreenKey(e);

    internal bool TryHandleFullScreenKey(KeyEventArgs e)
    {
        if (e.Handled || !IsFullScreenKey(e.Key, e.KeyModifiers)) return false;
        e.Handled = true;
        ToggleFullScreen();
        return true;
    }

    private void SetUpFullScreen()
    {
        BuildTitleBar();
        TerminalPage.FullScreenRequested += ToggleFullScreen;
        UsageDetail.FullScreenRequested += ToggleFullScreen;
        AccountStatisticsPage.FullScreenRequested += ToggleFullScreen;

        if (OperatingSystem.IsWindows() && !Screenshot.Active)
        {
            ExtendClientAreaToDecorationsHint = true;
            ExtendClientAreaChromeHints = ExtendClientAreaChromeHints.PreferSystemChrome;
            ExtendClientAreaTitleBarHeightHint = TitleBarHeight;
        }

        PropertyChanged += OnFullScreenPropertyChanged;
        UpdateFullScreenChrome();
    }

    private void BuildTitleBar()
    {
        // Background stays null so Avalonia's Win32 WM_NCHITTEST treats empty space as HTCAPTION (native drag, double-click maximize, Snap).
        var bar = new Grid
        {
            Name = "CustomTitleBar",
            Height = TitleBarHeight,
            ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto"),
            IsVisible = false,
        };

        var left = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Margin = new Thickness(12, 0, 8, 0),
            VerticalAlignment = VerticalAlignment.Center,
            IsHitTestVisible = false,
        };
        using (var iconStream = AssetLoader.Open(new Uri("avares://BoosterAI/Assets/boosterai-small.png")))
        {
            left.Children.Add(new Image
            {
                Source = new Bitmap(iconStream),
                Width = 16,
                Height = 16,
                VerticalAlignment = VerticalAlignment.Center,
            });
        }
        var title = new TextBlock
        {
            VerticalAlignment = VerticalAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        title.Classes.Add("caption");
        title[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MutedBrush");
        title.Bind(TextBlock.TextProperty, this.GetObservable(TitleProperty));
        left.Children.Add(title);
        Grid.SetColumn(left, 0);
        bar.Children.Add(left);

        _titleBarFullScreenIcon = new PathShape();
        _titleBarFullScreenButton = new Button
        {
            Name = "TitleBarFullScreenButton",
            Content = _titleBarFullScreenIcon,
        };
        _titleBarFullScreenButton.Classes.Add("titlebar-button");
        _titleBarFullScreenButton.Click += OnToggleFullScreen;
        Grid.SetColumn(_titleBarFullScreenButton, 2);
        bar.Children.Add(_titleBarFullScreenButton);

        // Space reserved for Windows' native Minimize / Maximize / Close caption buttons (3 × 46 px = 138 px).
        // Non-interactive placeholder glyphs show only in --fake-titlebar screenshots on headless Linux.
        _fakeCaptionButtons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            IsVisible = false,
            IsHitTestVisible = false,
        };
        _fakeCaptionButtons.Children.Add(PreviewCaptionGlyph("M0,5 L10,5"));
        _fakeCaptionButtons.Children.Add(PreviewCaptionGlyph("M0.5,0.5 L9.5,0.5 L9.5,9.5 L0.5,9.5 Z"));
        _fakeCaptionButtons.Children.Add(PreviewCaptionGlyph("M0.5,0.5 L9.5,9.5 M9.5,0.5 L0.5,9.5"));

        var captionReserve = new Panel
        {
            Width = WindowsCaptionButtonsWidth,
            Height = TitleBarHeight,
            IsHitTestVisible = false,
        };
        captionReserve.Children.Add(_fakeCaptionButtons);
        Grid.SetColumn(captionReserve, 3);
        bar.Children.Add(captionReserve);

        _titleBar = bar;
        SetTopChrome(bar);
    }

    private static Border PreviewCaptionGlyph(string data)
    {
        var path = new PathShape
        {
            Data = Geometry.Parse(data),
            Width = 10,
            Height = 10,
            Stretch = Stretch.None,
            StrokeThickness = 1,
            StrokeLineCap = PenLineCap.Round,
            StrokeJoin = PenLineJoin.Round,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        path[!Avalonia.Controls.Shapes.Shape.StrokeProperty] = new DynamicResourceExtension("MutedBrush");
        return new Border
        {
            Width = 46,
            Height = TitleBarHeight,
            Child = path,
        };
    }

    /// <summary>Enables the Windows custom title-bar preview in headless screenshots and tests (<c>--fake-titlebar</c>).</summary>
    internal void EnableFakeTitleBar()
    {
        _fakeTitleBar = true;
        UpdateFullScreenChrome();
    }

    internal void ToggleFullScreen() => SetFullScreen(!IsFullScreen);

    internal void SetFullScreen(bool fullScreen)
    {
        if (fullScreen == IsFullScreen) return;
        var returnMode = WindowState is WindowState.Normal or WindowState.Maximized ? WindowState : _stateBeforeFullScreen;
        if (fullScreen) CaptureNormalPlacement();
        _placingWindow = true;
        try
        {
            WindowState = fullScreen ? WindowState.FullScreen : returnMode;
            _stateBeforeFullScreen = returnMode;
            if (!fullScreen && returnMode == WindowState.Normal && WindowState == WindowState.Normal && _rememberedSize is not null)
            {
                ApplyRememberedBounds();
                UpdateLayout();
            }
        }
        finally { _placingWindow = false; }

        RememberVisibleMode();
        if (_terminalOpen) Dispatcher.UIThread.Post(TerminalPage.FocusTerminal);
    }

    private void OnToggleFullScreen(object? sender, RoutedEventArgs e) => ToggleFullScreen();

    private void OnFullScreenPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property == WindowStateProperty)
        {
            var oldState = e.OldValue is WindowState prev ? prev : WindowState.Normal;
            var newState = WindowState;
            if (oldState is WindowState.Normal or WindowState.Maximized && newState == WindowState.FullScreen)
                _stateBeforeFullScreen = oldState;
            if (newState == WindowState.Minimized)
                _wasFullScreenBeforeMinimize = oldState == WindowState.FullScreen;
            else if (newState is WindowState.Normal or WindowState.Maximized)
            {
                _wasFullScreenBeforeMinimize = false;
                _stateBeforeFullScreen = newState;
            }
            else if (newState == WindowState.FullScreen)
            {
                _wasFullScreenBeforeMinimize = false;
            }

            UpdateFullScreenChrome();

            if (_terminalOpen && (oldState == WindowState.FullScreen || newState == WindowState.FullScreen))
            {
                ReconcileTerminalLayout(TerminalPage.AvailableSize());
                TerminalPage.ResendSize();
                Dispatcher.UIThread.Post(() =>
                {
                    if (!_terminalOpen) return;
                    ReconcileTerminalLayout(TerminalPage.AvailableSize());
                    TerminalPage.ResendSize();
                }, DispatcherPriority.Loaded);
            }
            return;
        }

        if (e.Property == IsExtendedIntoWindowDecorationsProperty || e.Property == OffScreenMarginProperty)
            UpdateFullScreenChrome();
    }

    private void UpdateFullScreenChrome()
    {
        var full = IsFullScreen;
        var customTitleBar = HasCustomTitleBar;
        var showTitleBar = customTitleBar && !full;
        var showHeaderButton = full || !customTitleBar;

        if (OperatingSystem.IsWindows() && !Screenshot.Active && ExtendClientAreaToDecorationsHint)
        {
            ExtendClientAreaChromeHints = full ? ExtendClientAreaChromeHints.NoChrome : ExtendClientAreaChromeHints.PreferSystemChrome;
            ExtendClientAreaTitleBarHeightHint = full ? 0 : TitleBarHeight;
        }

        MinHeight = showTitleBar ? BaseMinHeight + TitleBarHeight : BaseMinHeight;
        SetShellMargin(IsExtendedIntoWindowDecorations && !full ? OffScreenMargin : default);

        if (_titleBar is not null) _titleBar.IsVisible = showTitleBar;
        if (_fakeCaptionButtons is not null) _fakeCaptionButtons.IsVisible = _fakeTitleBar && showTitleBar;
        if (_titleBarFullScreenButton is not null && _titleBarFullScreenIcon is not null)
            ApplyFullScreenButtonLook(_titleBarFullScreenButton, _titleBarFullScreenIcon, full);

        MainFullScreenButton.IsVisible = showHeaderButton;
        ApplyFullScreenButtonLook(MainFullScreenButton, MainFullScreenIcon, full);
        TerminalPage.SetFullScreenState(full, showHeaderButton);
        UsageDetail.SetFullScreenState(full, showHeaderButton);
        AccountStatisticsPage.SetFullScreenState(full, showHeaderButton);
    }

    internal static void ApplyFullScreenButtonLook(Button button, PathShape icon, bool isFullScreen)
    {
        var iconKey = isFullScreen ? "ExitFullScreenIcon" : "FullScreenIcon";
        if (Application.Current?.TryGetResource(iconKey, null, out var res) == true && res is Geometry geo)
            icon.Data = geo;
        AutomationProperties.SetName(button, Loc.Get(isFullScreen ? "fullscreen.exit" : "fullscreen.enter"));
        ToolTip.SetTip(button, Loc.Get(isFullScreen ? "fullscreen.exit.tip" : "fullscreen.enter.tip"));
    }
}
