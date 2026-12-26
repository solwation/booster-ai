using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;

namespace BoosterAI;

/// <summary>
/// #756: a dashboard popup (chiefly an issue's details) in its own movable, resizable window over the pane that asked for it (#778), instead of
/// drawn inside the Issueflow pane. It hosts an <see cref="IssueflowView"/> on the popup's route, so the page gets the same
/// profile, navigation limits, sign-in and zoom as the pane. One window per route: asking again brings it forward. Escape (the
/// page's own, or here while the page has no focus) and the window's close button close it; so does a change of the token.
/// </summary>
internal sealed class IssueflowPopupWindow : ZoomableWindow
{
    private static readonly Dictionary<string, IssueflowPopupWindow> Windows = new(StringComparer.Ordinal);

    /// <summary>The page has its own zoom (the pane's); the window keeps the size it was given rather than the app zoom's.</summary>
    protected override bool ScalesWindowSize => false;

    private IssueflowPopupWindow(IssueflowPopup popup, Size size)
    {
        Title = popup.Title;
        Icon = new WindowIcon(AssetLoader.Open(new Uri("avares://BoosterAI/Assets/boosterai.ico")));
        MinWidth = Math.Min(IssueflowSession.PopupMinWidth, size.Width);
        MinHeight = Math.Min(IssueflowSession.PopupMinHeight, size.Height);
        Width = size.Width;
        Height = size.Height;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        Content = new IssueflowView(popup.Url, () => Close());
        KeyDown += (_, e) =>
        {
            if (e.Key != Key.Escape || e.KeyModifiers != KeyModifiers.None) return;
            e.Handled = true;
            Close();
        };
        void TokenChanged() => Dispatcher.UIThread.Post(() => Close());
        IssueflowCredentials.Current.Changed += TokenChanged;
        Closed += (_, _) =>
        {
            IssueflowCredentials.Current.Changed -= TokenChanged;
            if (Windows.TryGetValue(popup.Url, out var open) && open == this) Windows.Remove(popup.Url);
        };
    }

    /// <summary>
    /// Shows <paramref name="popup"/> centred over <paramref name="anchor"/>, the Issueflow page that asked for it (#778): a pane in the
    /// main window or a detached one, or another popup; the window it is in owns the popup. Without a visible anchor it opens over the
    /// main window. A window that already shows the route is brought forward instead.
    /// </summary>
    internal static void Show(IssueflowPopup popup, Visual? anchor = null)
    {
        if (Windows.TryGetValue(popup.Url, out var open))
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }
        var main = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        var from = anchor is { IsEffectivelyVisible: true } && TopLevel.GetTopLevel(anchor) is Window { IsVisible: true } shown
            && shown.WindowState != WindowState.Minimized ? shown : null;
        var owner = from ?? main;
        var pane = from is not null && anchor is { Bounds: { Width: > 0, Height: > 0 } bounds }
            ? new PixelRect(anchor.PointToScreen(default), anchor.PointToScreen(new Point(bounds.Width, bounds.Height)))
            : (PixelRect?)null;
        var screen = pane is { } over ? owner?.Screens.ScreenFromPoint(over.Center) : owner?.Screens.ScreenFromWindow(owner);
        var window = new IssueflowPopupWindow(popup, FitSize(popup.Width, popup.Height, IssueflowViewState.Current.Zoom,
            screen?.WorkingArea.ToRect(screen.Scaling).Size));
        if (pane is { } target && screen is not null)
        {
            window.WindowStartupLocation = WindowStartupLocation.Manual;
            window.Position = CenterOver(target, PixelSize.FromSize(new Size(window.Width, window.Height), screen.Scaling),
                screen.WorkingArea);
        }
        Windows[popup.Url] = window;
        if (owner is { IsVisible: true }) window.Show(owner);
        else window.Show();
    }

    /// <summary>
    /// #778: the corner that centres a window of <paramref name="size"/> over <paramref name="pane"/>, moved as little as needed to
    /// keep it within the screen's working <paramref name="area"/> (its top-left corner wins when the window is larger).
    /// </summary>
    internal static PixelPoint CenterOver(PixelRect pane, PixelSize size, PixelRect area)
    {
        var x = pane.X + (pane.Width - size.Width) / 2;
        var y = pane.Y + (pane.Height - size.Height) / 2;
        return new PixelPoint(Math.Max(area.X, Math.Min(x, area.Right - size.Width)), Math.Max(area.Y, Math.Min(y, area.Bottom - size.Height)));
    }

    /// <summary>
    /// The window size for a page of <paramref name="width"/>×<paramref name="height"/> CSS pixels at the page's
    /// <paramref name="zoom"/>, within 90 % of the screen's working <paramref name="area"/> when it is known.
    /// </summary>
    internal static Size FitSize(double width, double height, double zoom, Size? area)
    {
        zoom = IssueflowViewState.NormalizeZoom(zoom);
        var size = new Size(width * zoom, height * zoom);
        return area is { Width: > 0, Height: > 0 } screen
            ? new Size(Math.Min(size.Width, screen.Width * 0.9), Math.Min(size.Height, screen.Height * 0.9))
            : size;
    }
}
