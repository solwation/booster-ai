using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;

namespace BoosterAI;

public partial class MainWindow
{
    private readonly bool _startInBackground;
    private MainWindowSize? _rememberedSize;
    private string? _placementFile;
    private DispatcherTimer? _placementSave;
    private WindowState? _pendingVisibleMode;
    private bool _placingWindow, _placementOpened, _placementCaptureQueued;
    // #643: a snapped frame restored at start. Windows only knows it as a normal window, so the saved normal size is kept while the
    // frame stays put, and dragging it loose releases it to that size as Windows does for its own snapped windows.
    private PixelRect? _restoredSnap;
    private bool _keepNormalWhileSnapped;
    private (PixelPoint Cursor, PixelRect Outer, int Width, int Height)? _snapRelease;
    private bool _snapReleaseArmed, _snapReleaseSized;

    private WindowState RememberedReturnMode => _rememberedSize?.Maximized == true ? WindowState.Maximized : WindowState.Normal;
    private WindowState RememberedMode => _rememberedSize?.FullScreen == true ? WindowState.FullScreen : RememberedReturnMode;

    private bool CanRememberPlacement =>
        _placementOpened && !_placingWindow && _pendingVisibleMode is null && IsVisible && _rememberedSize is not null;

    /// <summary>Enabled only for the real GUI. Screenshots and previews never touch the user's placement.</summary>
    internal void RememberSize(string? file = null)
    {
        _placementFile = file ?? MainWindowSize.StateFile;
        _rememberedSize = MainWindowSize.Read(_placementFile);
        _pendingVisibleMode = RememberedMode;
        ApplyRememberedBounds();
        // The native window needs its underlying position and return mode before it can enter full screen.
        if (!_startInBackground) WindowState = RememberedReturnMode;

        _placementSave = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        _placementSave.Tick += (_, _) => FlushRememberedPlacement();
        Opened += (_, _) =>
        {
            var first = !_placementOpened;
            _placementOpened = true;
            if (!_placingWindow && (!first || !_startInBackground)) RestorePendingPlacement();
        };
        Resized += (_, _) => QueueNormalPlacement();
        PositionChanged += (_, _) => QueueNormalPlacement();
        PropertyChanged += OnPlacementStateChanged;
        if (OperatingSystem.IsWindows()) Win32Properties.AddWndProcHookCallback(this, ReleaseRestoredSnap);
        Closing += (_, _) => FlushRememberedPlacement();
        Closed += (_, _) =>
        {
            _placementOpened = false;
            _placementSave.Stop();
        };
    }

    private void ApplyRememberedBounds()
    {
        if (_rememberedSize is not { } saved) return;
        var screens = Screens.All.Select(ToArea).ToList();
        // A snap is only shown again on Windows and on its own screen; otherwise the normal placement applies.
        if (OperatingSystem.IsWindows() && saved.Snap is { } snap && WindowSnap.Decide(snap, screens, MinWidth, MinHeight) is { } target)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(target.X, target.Y);
            Width = target.Width;
            Height = target.Height;
            _restoredSnap = target.Visible;
            _keepNormalWhileSnapped = true;
            return;
        }
        var placement = WindowPlacement.Decide(saved, screens, MinWidth, MinHeight);
        if (placement is { X: { } x, Y: { } y })
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = new PixelPoint(x, y);
        }
        Width = placement.Width;
        Height = placement.Height;
    }

    private void RestorePendingPlacement()
    {
        if (_pendingVisibleMode is not { } target) return;
        // The native first show can report a different state. Reapply the intended mode before recording it.
        ApplyVisibleMode(target);
        _pendingVisibleMode = null;
    }

    private void ApplyVisibleMode(WindowState target)
    {
        if (target != WindowState.FullScreen)
        {
            if (WindowState == WindowState.Normal) ApplyRememberedBounds();
            WindowState = target;
            return;
        }

        if (WindowState != WindowState.FullScreen)
        {
            if (WindowState != RememberedReturnMode || WindowState == WindowState.Normal)
            {
                // A minimized native window can have an off-screen rectangle. Place its normal window first
                // so the platform picks the same monitor for full screen and keeps a usable restore rectangle.
                WindowState = WindowState.Normal;
                ApplyRememberedBounds();
                UpdateLayout();
                WindowState = RememberedReturnMode;
            }
            WindowState = WindowState.FullScreen;
        }
        _stateBeforeFullScreen = RememberedReturnMode;
    }

    private void OnPlacementStateChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != WindowStateProperty || _placingWindow || !_placementOpened) return;
        var state = WindowState;
        if (state == WindowState.Minimized)
        {
            _pendingVisibleMode ??= e.OldValue is WindowState.FullScreen ? WindowState.FullScreen : RememberedMode;
            FlushRememberedPlacement();
            return;
        }

        if (_pendingVisibleMode is not null)
        {
            // Some platform restores bypass the system-command hook. Settle after that native transition returns.
            Dispatcher.UIThread.Post(() =>
            {
                if (_placementOpened && IsVisible && WindowState != WindowState.Minimized) RestorePendingPlacement();
            }, DispatcherPriority.Send);
            return;
        }

        // Leaving native full screen on the way to minimizing can briefly report Normal or Maximized.
        // Keep full screen until the resulting visible mode has settled.
        if (state != WindowState.FullScreen && _rememberedSize?.FullScreen == true)
            Dispatcher.UIThread.Post(RememberVisibleMode, DispatcherPriority.Send);
        else RememberVisibleMode();
    }

    private void ObserveVisibleMode()
    {
        var fullScreen = WindowState == WindowState.FullScreen;
        _rememberedSize = _rememberedSize! with
        {
            FullScreen = fullScreen,
            Maximized = (fullScreen ? _stateBeforeFullScreen : WindowState) == WindowState.Maximized,
        };
    }

    private void RememberVisibleMode()
    {
        if (!CanRememberPlacement || WindowState == WindowState.Minimized) return;
        ObserveVisibleMode();
        if (WindowState == WindowState.Normal) QueueNormalPlacement();
        SchedulePlacementSave();
    }

    private void QueueNormalPlacement()
    {
        if (_placementCaptureQueued || !CanRememberPlacement || WindowState != WindowState.Normal) return;
        _placementCaptureQueued = true;
        // Win32 sends resize before the new window state. Sample only once both notifications have settled.
        Dispatcher.UIThread.Post(() =>
        {
            _placementCaptureQueued = false;
            if (!CanRememberPlacement || WindowState != WindowState.Normal) return;
            CaptureNormalPlacement();
            SchedulePlacementSave();
        }, DispatcherPriority.Send);
    }

    private void CaptureNormalPlacement()
    {
        if (!CanRememberPlacement || WindowState != WindowState.Normal) return;
        if (OperatingSystem.IsWindows() && CaptureSnappedPlacement()) return;
        _rememberedSize = _rememberedSize!.Observe(ClientSize.Width, ClientSize.Height, normal: true, maximized: false) with { Snap = null };
        if (Screens.ScreenFromWindow(this) is { } screen)
            _rememberedSize = _rememberedSize.AtPosition(Position.X, Position.Y, ToArea(screen));
    }

    /// <summary>
    /// Records a snapped window (#643): Avalonia reports it as Normal with the snapped bounds, which must not become the normal size.
    /// The snapped frame is saved beside the normal placement, which comes from Windows' restore rectangle, or stays the saved one
    /// while the window is a snap BoosterAI restored itself.
    /// </summary>
    private bool CaptureSnappedPlacement()
    {
        if (TryGetPlatformHandle()?.Handle is not { } hwnd || WindowSnapNative.Read(hwnd) is not { } frame
            || Screens.ScreenFromWindow(this) is not { } screen) return false;
        var area = ToArea(screen);
        var restored = _restoredSnap is { } snapRect && WindowSnap.Near(frame.Visible, snapRect, 4 * WindowSnap.Tolerance(area.Scaling));
        if (!restored && !WindowSnap.IsSnapped(frame.Arranged, frame.Outer, frame.NormalOuter, frame.Visible, area))
        {
            _restoredSnap = null;
            _keepNormalWhileSnapped = false;
            return false;
        }

        var next = _rememberedSize! with
        {
            Maximized = false,
            Snap = new WindowSnap(area, frame.Visible.X, frame.Visible.Y, frame.Visible.Width, frame.Visible.Height,
                Position.X, Position.Y, ClientSize.Width, ClientSize.Height),
        };
        // Snapping again (Win+arrow) from a restored snap makes Windows take that snap as its restore rectangle: keep the saved one.
        if (!_keepNormalWhileSnapped && Screens.ScreenFromBounds(frame.NormalOuter) is { } normalScreen)
        {
            var normalArea = ToArea(normalScreen);
            var client = WindowSnap.NormalClient(frame.NormalOuter, frame.Outer, ClientSize, area.Scaling, normalArea.Scaling);
            next = next.Observe(client.Width, client.Height, normal: true, maximized: false)
                .AtPosition(frame.NormalOuter.X, frame.NormalOuter.Y, normalArea);
        }
        _rememberedSize = next;
        return true;
    }

    /// <summary>
    /// Windows releases its own snapped windows to their normal size when they are dragged loose; it does not know a snap BoosterAI
    /// restored, so the drag rectangle gets that size here. Resizing the frame instead makes it the new normal window.
    /// </summary>
    private nint ReleaseRestoredSnap(nint hwnd, uint message, nint wParam, nint lParam, ref bool handled)
    {
        switch (message)
        {
            case WindowSnapNative.WmEnterSizeMove:
                _snapRelease = null;
                _snapReleaseSized = false;
                _snapReleaseArmed = _keepNormalWhileSnapped && WindowState == WindowState.Normal && _rememberedSize is not null;
                if (_snapReleaseArmed && WindowSnapNative.Cursor() is { } cursor && WindowSnapNative.Outer(hwnd) is { } outer)
                {
                    var scale = RenderScaling > 0 ? RenderScaling : 1;
                    var chromeWidth = outer.Width - (int)Math.Round(ClientSize.Width * scale);
                    var chromeHeight = outer.Height - (int)Math.Round(ClientSize.Height * scale);
                    _snapRelease = (cursor, outer, (int)Math.Round(_rememberedSize!.Width * scale) + chromeWidth,
                        (int)Math.Round(_rememberedSize.Height * scale) + chromeHeight);
                }
                else _snapReleaseArmed = false;
                break;
            case WindowSnapNative.WmSizing when _snapReleaseArmed:
                _snapReleaseArmed = false;
                _restoredSnap = null;
                _keepNormalWhileSnapped = false;
                break;
            case WindowSnapNative.WmMoving when _snapReleaseArmed && _snapRelease is { } release && lParam != 0:
                var rect = WindowSnap.Release(WindowSnapNative.Cursor() ?? release.Cursor,
                    new PixelPoint(release.Cursor.X - release.Outer.X, release.Cursor.Y - release.Outer.Y),
                    release.Outer.Width, release.Width, release.Height);
                WindowSnapNative.WriteRect(lParam, rect);
                if (!_snapReleaseSized)
                {
                    // Loose now: whatever follows is an ordinary normal window again.
                    _snapReleaseSized = true;
                    _restoredSnap = null;
                    _keepNormalWhileSnapped = false;
                    WindowSnapNative.Place(hwnd, rect);
                }
                break;
            case WindowSnapNative.WmExitSizeMove:
                _snapReleaseArmed = false;
                _snapRelease = null;
                break;
        }
        return 0;
    }

    private void SchedulePlacementSave()
    {
        _placementSave?.Stop();
        _placementSave?.Start();
    }

    private void FlushRememberedPlacement()
    {
        _placementSave?.Stop();
        if (_placementFile is not { } file) return;
        if (CanRememberPlacement && WindowState != WindowState.Minimized) ObserveVisibleMode();
        CaptureNormalPlacement();
        _rememberedSize?.Save(file);
    }

    public override void Hide()
    {
        if (CanRememberPlacement && WindowState != WindowState.Minimized)
        {
            FlushRememberedPlacement();
            _pendingVisibleMode = RememberedMode;
        }
        base.Hide();
    }

    internal void ShowRestored()
    {
        if (IsVisible && WindowState != WindowState.Minimized && _pendingVisibleMode is null) return;
        _placingWindow = true;
        try
        {
            if (_rememberedSize is not null)
            {
                _pendingVisibleMode ??= _wasFullScreenBeforeMinimize ? WindowState.FullScreen : RememberedMode;
                if (_pendingVisibleMode != WindowState.FullScreen) ApplyVisibleMode(_pendingVisibleMode.Value);
                else if (!IsVisible && WindowState != WindowState.FullScreen)
                {
                    WindowState = WindowState.Normal;
                    ApplyRememberedBounds();
                }
            }
            else if (WindowState == WindowState.Minimized) RestoreSizeState();
            Show();
            RestorePendingPlacement();
        }
        finally { _placingWindow = false; }
    }

    private static ScreenArea ToArea(Avalonia.Platform.Screen s) =>
        new(s.Bounds.X, s.Bounds.Y, s.Bounds.Width, s.Bounds.Height,
            s.WorkingArea.X, s.WorkingArea.Y, s.WorkingArea.Width, s.WorkingArea.Height, s.Scaling, s.IsPrimary);

    internal void RestoreSizeState() => WindowState = _pendingVisibleMode
        ?? (_wasFullScreenBeforeMinimize ? WindowState.FullScreen : RememberedMode);

    internal Task<bool> InstallAvailableAppUpdateAsync() =>
        _vm.CanInstallAppUpdate ? _vm.Update.InstallAsync(FlushRememberedPlacement) : Task.FromResult(false);
}
