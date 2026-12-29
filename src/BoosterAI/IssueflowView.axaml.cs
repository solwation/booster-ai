using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Web.WebView2.Core;
using System.Runtime.InteropServices;

namespace BoosterAI;

public partial class IssueflowView : UserControl
{
    private readonly string? _popupUrl;
    private readonly Action? _close;

    public IssueflowView() : this(null, null) { }

    /// <param name="popupUrl">#756: the dashboard popup page this view shows in its own window; null for the pane's dashboard.</param>
    /// <param name="close">Closes that window when the page asks (<c>issueflow:close:1</c>).</param>
    internal IssueflowView(string? popupUrl, Action? close)
    {
        _popupUrl = popupUrl;
        _close = close;
        InitializeComponent();
        if (OperatingSystem.IsWindows() && !Screenshot.Active && IssueflowCredentials.Current.IsValidated)
            Start();
    }

    /// <summary>#769: an Issueflow page can show here: Windows with the WebView2 runtime and a validated token.</summary>
    internal static bool CanShow
    {
        get
        {
            if (!OperatingSystem.IsWindows() || Screenshot.Active || !IssueflowCredentials.Current.IsValidated) return false;
            try { return !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString()); }
            catch (Exception) { return false; } // No WebView2 runtime.
        }
    }

    private void OnRetry(object? sender, RoutedEventArgs e) => Start();

    /// <summary>
    /// Something is drawn over this pane: a pane drag (dimmed as the dragged one, or framed as where it drops, #773) or a popup over all
    /// panes (#781). The page hides meanwhile, since its native window would cover it, and then shows again as it was. Nothing reloads.
    /// </summary>
    internal bool Covered
    {
        get => _covered;
        set
        {
            if (_covered == value) return;
            _covered = value;
            StatusPanel.IsVisible = !value;
            (Browser.Child as IssueflowBrowser)?.Cover(value);
        }
    }
    private bool _covered;

    private void Start()
    {
        Retry.IsVisible = false;
        Status.Text = Loc.Get("issueflow.loading");
        var browser = new IssueflowBrowser(failed =>
        {
            if (Browser.Child != failed) return;
            Browser.Child = null;
            Status.Text = Loc.Get("issueflow.failed");
            Retry.IsVisible = true;
        }, _popupUrl, _close);
        if (_covered) browser.Cover(true);
        Browser.Child = browser;
    }
}

/// <summary>
/// The native child window for an Issueflow page: the pane's dashboard, or with <paramref name="popupUrl"/> a dashboard popup page
/// in its own window (#756). The pane's page is kept by <see cref="Pane"/> and survives this window (#759): it moves to the next
/// pane that shows Issueflow instead of reloading. A popup's page lives exactly as long as this window.
/// </summary>
internal sealed class IssueflowBrowser(Action<IssueflowBrowser> failed, string? popupUrl = null, Action? close = null) : NativeControlHost
{
    /// <summary>#759: the app's one pane page. Closed when the token changes or is removed and when the app exits.</summary>
    internal static IssueflowKeeper<IssueflowBrowser> Pane { get; } = new(keeper => new IssueflowPage(keeper, null, null));

    /// <summary>#766: the dashboard notified; raised on the UI thread.</summary>
    internal static event Action<IssueflowNotice>? Notified;

    internal static Task<string?> RemainingAsync(string repository, int number) =>
        Pane.Page is IssueflowPage page ? page.RemainingAsync(repository, number) : Task.FromResult<string?>(null);
    /// <summary>The setting that lets BoosterAI show the notifications; off, the page is not given the permission.</summary>
    internal static Func<bool> CatchesNotices { get; set; } = () => false;
    internal static void RaiseNotice(IssueflowNotice notice) => Notified?.Invoke(notice);

    private readonly IssueflowKeeper<IssueflowBrowser> _keeper = popupUrl is null
        ? Pane
        : new IssueflowKeeper<IssueflowBrowser>(keeper => new IssueflowPage(keeper, popupUrl, close));
    private nint _hwnd;
    private bool _covered;

    /// <summary>
    /// Hides or shows the page shown here while a pane drag (#773) or a popup (#781) draws over it. This control hides too: Avalonia
    /// keeps the page in native windows of its own, which would still lie over the drawing with only the page hidden.
    /// </summary>
    internal void Cover(bool covered)
    {
        _covered = covered;
        _keeper.Cover(this, covered);
        IsVisible = !covered;
    }

    private IReadOnlyList<PixelRect> _holes = [];
    /// <summary>#783: what the window's own notice and card cover of this page now, left out of its native window.</summary>
    internal IReadOnlyList<PixelRect> Holes => _holes;

    // Every layout pass: the notice or card showed, moved, grew or went away, or this page did.
    private void UpdateHoles(object? sender, EventArgs e)
    {
        if (TopLevel.GetTopLevel(this) is not { } root) return;
        var over = root is IOverNativePages window && NativeCutouts.In(this, root) is { } page
            ? NativeCutouts.Holes(page, window.OverNativePages.Select(v => NativeCutouts.In(v, root)).OfType<Rect>(), root.RenderScaling) : [];
        if (over.SequenceEqual(_holes)) return;
        _holes = over;
        ApplyHoles();
    }

    // Avalonia's holder window around the page's own: the page, its browser windows and the holder are all cut.
    private void ApplyHoles()
    {
        if (_hwnd != 0 && OperatingSystem.IsWindows()) NativeCutouts.Apply(NativeCutouts.GetParent(_hwnd), _holes);
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        LayoutUpdated -= UpdateHoles;
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        LayoutUpdated += UpdateHoles;
        try { base.OnAttachedToVisualTree(e); }
        catch (InvalidOperationException) { Dispatcher.UIThread.Post(() => failed(this)); }
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        var child = base.CreateNativeControlCore(parent);
        var hwnd = _hwnd = child.Handle;
        // Let Avalonia finish attaching the native child before WebView2 shows the page in it.
        Dispatcher.UIThread.Post(() =>
        {
            if (hwnd == _hwnd) ApplyHoles(); // now in its holder window
            if (hwnd != _hwnd || !IssueflowCredentials.Current.IsValidated) return;
            _keeper.Attach(this, hwnd, () => failed(this));
            if (_covered) _keeper.Cover(this, true);
        });
        return child;
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        _hwnd = 0;
        // Before the child window goes: the pane's page moves to the parking window, a popup's page ends with its window.
        if (ReferenceEquals(_keeper, Pane)) _keeper.Detach(this);
        else _keeper.Close();
        base.DestroyNativeControlCore(control);
    }

    private const int VkReturn = 0x0D;

    /// <summary>#755: Ctrl+Shift+Enter, first press only (no Alt, no auto-repeat), as the terminal view's pane shortcut (#532).</summary>
    internal static bool IsMaximizeShortcut(bool keyDown, uint virtualKey, bool repeat, bool ctrl, bool shift, bool alt) =>
        keyDown && virtualKey == VkReturn && !repeat && ctrl && shift && !alt;
}

/// <summary>
/// One WebView2 controller with the Issueflow profile, navigation limits, sign-in and zoom, shown in a host's child window or parked
/// hidden in <see cref="IssueflowParking"/> (#759). It is created under the parking window and only then moved to its host, so a
/// host that goes away during the slow first start never breaks it. Only the pane's page remembers its page and zoom and takes the
/// maximize shortcut.
/// </summary>
internal sealed class IssueflowPage(IssueflowKeeper<IssueflowBrowser> keeper, string? popupUrl, Action? close)
    : IIssueflowPage<IssueflowBrowser>
{
    private CoreWebView2Controller? _controller;
    private IssueflowBrowser? _host;
    private TopLevel? _root;
    private nint _parent;
    private bool _started, _loaded, _closed, _covered, _focused;

    public void Show(IssueflowBrowser host, nint parent)
    {
        Unhook();
        _covered = false;
        _host = host;
        _parent = parent;
        _root = TopLevel.GetTopLevel(host);
        if (_root is not null) _root.ScalingChanged += Resize;
        host.LayoutUpdated += Resize;
        StartOrPlace();
    }

    public void Park()
    {
        Unhook();
        _covered = false;
        StartOrPlace();
    }

    public void Cover(bool covered)
    {
        if (_covered == covered) return;
        _covered = covered;
        // #781: the keyboard goes from the page to the window, so what is drawn over it (a question) gets the keys.
        if (covered && _focused && _root is WindowBase { IsActive: true } && _root.TryGetPlatformHandle() is { HandleDescriptor: "HWND" } window)
            SetFocus(window.Handle);
        if (_parent != 0) Place();
    }

    private void StartOrPlace()
    {
        if (!_started)
        {
            _started = true;
            _ = InitializeAsync();
        }
        else Place();
    }

    public void Close()
    {
        _closed = true;
        Unhook();
        try { _controller?.Close(); }
        catch (Exception) { /* The browser process may already have exited. */ }
        _controller = null;
    }

    private void Unhook()
    {
        if (_host is not null) _host.LayoutUpdated -= Resize;
        if (_root is not null) _root.ScalingChanged -= Resize;
        _host = null;
        _root = null;
        _parent = 0;
    }

    /// <summary>Moves the controller to the host's window, sized and shown once loaded, or hides it in the parking window.</summary>
    private void Place()
    {
        if (_controller is not { } controller || _closed) return;
        try
        {
            if (_parent == 0)
            {
                controller.IsVisible = false;
                controller.ParentWindow = IssueflowParking.Handle;
                return;
            }
            if (controller.ParentWindow != _parent) controller.ParentWindow = _parent;
            Resize(null, EventArgs.Empty);
            controller.IsVisible = _loaded && !_covered;
        }
        catch (Exception) { Fail(); }
    }

    /// <summary>Read the already loaded board only. A parked board may still be available after switching panes.</summary>
    internal async Task<string?> RemainingAsync(string repository, int number)
    {
        try
        {
            if (_closed || !_loaded || _controller?.CoreWebView2 is not { } web || !IssueflowSession.IsDashboard(web.Source)) return null;
            var result = await web.ExecuteScriptAsync(IssueflowSession.TimeScript(repository, number));
            return !_closed && IssueflowSession.IsDashboard(web.Source) ? IssueflowSession.TimeLabel(result) : null;
        }
        catch (Exception) { return null; } // Navigation, shutdown or a failed WebView must not take down a tooltip.
    }

    private async Task InitializeAsync()
    {
        try
        {
            var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.Create), "BoosterAI", "Issueflow");
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
            if (_closed) return;
            var controller = await environment.CreateCoreWebView2ControllerAsync(IssueflowParking.Handle);
            if (_closed) { controller.Close(); return; }
            _controller = controller;
            controller.IsVisible = false;
            controller.GotFocus += (_, _) => _focused = true;
            controller.LostFocus += (_, _) => _focused = false;
            var web = controller.CoreWebView2;
            web.Settings.AreHostObjectsAllowed = false;
            web.Settings.AreDevToolsEnabled = false;
            web.Settings.IsPasswordAutosaveEnabled = false;
            web.Settings.IsGeneralAutofillEnabled = false;
            var session = new IssueflowSession();
            // #746: open as the last view was left; remember what the user changes.
            var state = IssueflowViewState.Current;
            controller.ZoomFactor = state.Zoom;
            if (popupUrl is null)
            {
                controller.ZoomFactorChanged += (_, _) =>
                {
                    if (!_closed) state.RememberZoom(controller.ZoomFactor);
                };
                web.SourceChanged += (_, _) =>
                {
                    if (!_closed) state.RememberPage(web.Source);
                };
            }
            web.NavigationStarting += (_, e) =>
            {
                e.Cancel = !IssueflowSession.IsDashboard(e.Uri);
                if (!e.Cancel) session.BeginNavigation();
            };
            // #755: the page owns the keyboard, so the terminal view never sees Ctrl+Shift+Enter; take it here instead.
            controller.AcceleratorKeyPressed += (_, e) =>
            {
                if (_closed || _host is null || popupUrl is not null || !IssueflowBrowser.IsMaximizeShortcut(
                        e.KeyEventKind == CoreWebView2KeyEventKind.KeyDown, e.VirtualKey, e.PhysicalKeyStatus.WasKeyDown != 0,
                        IsKeyDown(VkControl), IsKeyDown(VkShift), IsKeyDown(VkMenu))) return;
                e.Handled = true;
                Dispatcher.UIThread.Post(ToggleMaximized);
            };
            if (popupUrl is null)
            {
                // #766: BoosterAI shows the dashboard's notifications itself, so the page may ask for them. The grant is saved in the
                // Issueflow profile, or the page would read it as not given. The popup pages never notify.
                web.PermissionRequested += (_, e) =>
                {
                    if (e.PermissionKind != CoreWebView2PermissionKind.Notifications || !IssueflowBrowser.CatchesNotices()) return;
                    e.State = IssueflowSession.MayNotify(e.Uri, web.Source) ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny;
                };
                void OnNotification(object? _, CoreWebView2NotificationReceivedEventArgs e)
                {
                    // Never WebView2's own notification: with the setting off, none shows.
                    e.Handled = true;
                    e.Notification.ReportShown();
                    if (_closed || IssueflowSession.Notice(e.SenderOrigin, web.Source, e.Notification.Title, e.Notification.Body,
                            e.Notification.Tag, DateTimeOffset.UtcNow) is not { } notice) return;
                    Dispatcher.UIThread.Post(() => IssueflowBrowser.RaiseNotice(notice));
                }
                // An older WebView2 runtime does not have the event: the dashboard still works, without notifications from BoosterAI.
                try { web.NotificationReceived += OnNotification; }
                catch (Exception e) when (e is NotImplementedException or InvalidCastException or System.Runtime.InteropServices.COMException) { }
            }
            web.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (e.IsUserInitiated) ExternalLink.OpenHttp(e.Uri);
            };
            web.WebMessageReceived += (_, e) =>
            {
                if (_closed) return;
                try
                {
                    var json = e.WebMessageAsJson;
                    // #756: open popups (also from a popup page) in their own window; close this one when its page asks. Only
                    // while shown: a parked pane page still signs in, but opens nothing. Posted, so no window or controller is
                    // created or closed inside WebView2's own callback.
                    if (IssueflowSession.Popup(e.Source, web.Source, json) is { } popup)
                    {
                        // #778: over the pane (or popup) that shows this page, in whichever window it is.
                        if (_host is { } host) Dispatcher.UIThread.Post(() => IssueflowPopupWindow.Show(popup, host));
                    }
                    else if (popupUrl is not null && close is not null && IssueflowSession.IsClose(e.Source, web.Source, json))
                    {
                        if (_host is not null) Dispatcher.UIThread.Post(close);
                    }
                    else if (session.Reply(e.Source, web.Source, json,
                            IssueflowCredentials.Current.ValidatedToken) is { } reply)
                        web.PostWebMessageAsJson(reply);
                }
                catch (Exception) { Fail(); }
            };
            web.NavigationCompleted += (_, e) =>
            {
                if (_closed) return;
                if (e.IsSuccess)
                {
                    _loaded = true;
                    if (_parent != 0 && !_covered) controller.IsVisible = true;
                }
                else if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled) Fail();
            };
            web.ProcessFailed += (_, e) =>
            {
                if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
                    or CoreWebView2ProcessFailedKind.RenderProcessExited) Fail();
            };
            await web.AddScriptToExecuteOnDocumentCreatedAsync(IssueflowSession.IdentifyHost);
            if (_closed) return;
            Place();
            web.Navigate(popupUrl ?? state.StartUrl);
        }
        catch (Exception) { Fail(); } // Missing runtime, closed window or unavailable profile.
    }

    private const int VkShift = 0x10, VkControl = 0x11, VkMenu = 0x12;

    [DllImport("user32.dll")] private static extern short GetKeyState(int virtualKey);
    [DllImport("user32.dll")] private static extern nint SetFocus(nint window);

    private static bool IsKeyDown(int virtualKey) => OperatingSystem.IsWindows() && GetKeyState(virtualKey) < 0;

    /// <summary>Maximize the pane showing the page, or restore the layout, as its menu item does; then give the page its keyboard back.</summary>
    private void ToggleMaximized()
    {
        // The pane that shows the page now (#759: the page moves between panes).
        if (_closed || _host?.FindAncestorOfType<TerminalPaneView>() is not { } pane) return;
        pane.RequestMaximize();
        // The terminal view focuses the pane once laid out (Loaded); return the focus to the page after that.
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed || _parent == 0 || _controller is null) return;
            try { _controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic); }
            catch (Exception) { /* The browser process may already have exited. */ }
        }, DispatcherPriority.Background);
    }

    private void Fail() => Dispatcher.UIThread.Post(() =>
    {
        if (!_closed) keeper.Fail(this);
    });

    private void Resize(object? sender, EventArgs e)
    {
        if (_controller is null || _host is null || _root is null || _host.TransformToVisual(_root) is not { } transform) return;
        var bounds = new Rect(_host.Bounds.Size).TransformToAABB(transform);
        var size = PixelSize.FromSize(bounds.Size, _root.RenderScaling);
        var rect = new System.Drawing.Rectangle(0, 0, size.Width, size.Height);
        try
        {
            if (_controller.Bounds != rect) _controller.Bounds = rect;
        }
        catch (Exception) { Fail(); }
    }
}

/// <summary>
/// #759: a hidden, never shown top-level window that holds the pane's WebView2 page while no pane shows it, and where every page is
/// created. It lives as long as the app; WebView2 keeps the page's document and processes while it is parented here. Not a
/// message-only window: WebView2 documents that a WebView under HWND_MESSAGE cannot be reparented, and this one must move.
/// </summary>
internal static class IssueflowParking
{
    private static nint _handle;

    internal static nint Handle
    {
        get
        {
            if (_handle == 0)
            {
                _handle = CreateWindowExW(WsExToolWindow | WsExNoActivate, "STATIC", "BoosterAI Issueflow", WsPopup, 0, 0, 0, 0, 0, 0, 0, 0);
                if (_handle == 0) throw new InvalidOperationException("The Issueflow parking window could not be created.");
            }
            return _handle;
        }
    }

    // A popup that is never shown (no WS_VISIBLE), kept out of the taskbar and Alt+Tab and never activated.
    private const int WsPopup = unchecked((int)0x80000000), WsExToolWindow = 0x00000080, WsExNoActivate = 0x08000000;

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateWindowExW(int exStyle, string className, string windowName, int style, int x, int y,
        int width, int height, nint parent, nint menu, nint instance, nint param);
}
