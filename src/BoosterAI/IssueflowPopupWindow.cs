using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Platform;
using Avalonia.Threading;

namespace BoosterAI;

/// <summary>
/// #756: a dashboard popup (chiefly an issue's details) in its own movable, resizable window over the main window, instead of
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

    /// <summary>Shows <paramref name="popup"/> over the main window, or brings forward the window that already shows its route.</summary>
    internal static void Show(IssueflowPopup popup)
    {
        if (Windows.TryGetValue(popup.Url, out var open))
        {
            if (open.WindowState == WindowState.Minimized) open.WindowState = WindowState.Normal;
            open.Activate();
            return;
        }
        var owner = (Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        var screen = owner?.Screens.ScreenFromWindow(owner);
        var window = new IssueflowPopupWindow(popup, FitSize(popup.Width, popup.Height, IssueflowViewState.Current.Zoom,
            screen?.WorkingArea.ToRect(screen.Scaling).Size));
        Windows[popup.Url] = window;
        if (owner is { IsVisible: true }) window.Show(owner);
        else window.Show();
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
