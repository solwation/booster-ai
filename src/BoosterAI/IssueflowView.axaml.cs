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

    private void OnRetry(object? sender, RoutedEventArgs e) => Start();

    private void Start()
    {
        Retry.IsVisible = false;
        Status.Text = Loc.Get("issueflow.loading");
        Browser.Child = new IssueflowBrowser(failed =>
        {
            if (Browser.Child != failed) return;
            Browser.Child = null;
            Status.Text = Loc.Get("issueflow.failed");
            Retry.IsVisible = true;
        }, _popupUrl, _close);
    }
}

/// <summary>
/// Own the WebView2 controller for exactly the lifetime of Avalonia's child HWND: the pane's dashboard, or with
/// <paramref name="popupUrl"/> a dashboard popup page in its own window (#756). Both use the same profile, navigation limits,
/// sign-in and zoom; only the pane remembers its page and zoom and takes the maximize shortcut.
/// </summary>
internal sealed class IssueflowBrowser(Action<IssueflowBrowser> failed, string? popupUrl = null, Action? close = null) : NativeControlHost
{
    private CoreWebView2Controller? _controller;
    private int _generation;
    private TopLevel? _root;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        try { base.OnAttachedToVisualTree(e); }
        catch (InvalidOperationException) { Fail(_generation); }
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        var child = base.CreateNativeControlCore(parent);
        var generation = ++_generation;
        // Let Avalonia finish attaching the native child before WebView2 creates its controller.
        Dispatcher.UIThread.Post(() => _ = InitializeAsync(child.Handle, generation));
        return child;
    }

    private async Task InitializeAsync(nint hwnd, int generation)
    {
        if (generation != _generation || !IssueflowCredentials.Current.IsValidated) return;
        try
        {
            var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                Environment.SpecialFolderOption.Create), "BoosterAI", "Issueflow");
            var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
            if (generation != _generation) return;
            var controller = await environment.CreateCoreWebView2ControllerAsync(hwnd);
            if (generation != _generation) { controller.Close(); return; }
            _controller = controller;
            controller.IsVisible = false;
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
                    if (generation == _generation) state.RememberZoom(controller.ZoomFactor);
                };
                web.SourceChanged += (_, _) =>
                {
                    if (generation == _generation) state.RememberPage(web.Source);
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
                if (generation != _generation || popupUrl is not null || !IsMaximizeShortcut(e.KeyEventKind == CoreWebView2KeyEventKind.KeyDown, e.VirtualKey, e.PhysicalKeyStatus.WasKeyDown != 0,
                        IsKeyDown(VkControl), IsKeyDown(VkShift), IsKeyDown(VkMenu))) return;
                e.Handled = true;
                Dispatcher.UIThread.Post(() => ToggleMaximized(generation));
            };
            web.NewWindowRequested += (_, e) =>
            {
                e.Handled = true;
                if (e.IsUserInitiated) ExternalLink.OpenHttp(e.Uri);
            };
            web.WebMessageReceived += (_, e) =>
            {
                if (generation != _generation || !this.IsAttachedToVisualTree()) return;
                try
                {
                    var json = e.WebMessageAsJson;
                    // #756: open popups (also from a popup page) in their own window; close this one when its page asks.
                    // Posted, so no window or controller is created or closed inside WebView2's own callback.
                    if (IssueflowSession.Popup(e.Source, web.Source, json) is { } popup)
                        Dispatcher.UIThread.Post(() => IssueflowPopupWindow.Show(popup));
                    else if (popupUrl is not null && close is not null && IssueflowSession.IsClose(e.Source, web.Source, json))
                        Dispatcher.UIThread.Post(close);
                    else if (session.Reply(e.Source, web.Source, json,
                            IssueflowCredentials.Current.ValidatedToken) is { } reply)
                        web.PostWebMessageAsJson(reply);
                }
                catch (Exception) { Fail(generation); }
            };
            web.NavigationCompleted += (_, e) =>
            {
                if (generation != _generation) return;
                if (e.IsSuccess) controller.IsVisible = true;
                else if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled) Fail(generation);
            };
            web.ProcessFailed += (_, e) =>
            {
                if (e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
                    or CoreWebView2ProcessFailedKind.RenderProcessExited) Fail(generation);
            };
            await web.AddScriptToExecuteOnDocumentCreatedAsync(IssueflowSession.IdentifyHost);
            if (generation != _generation) return;
            _root = TopLevel.GetTopLevel(this);
            if (_root is not null) _root.ScalingChanged += Resize;
            LayoutUpdated += Resize;
            Resize(null, EventArgs.Empty);
            web.Navigate(popupUrl ?? state.StartUrl);
        }
        catch (Exception) { Fail(generation); } // Missing runtime, closed window or unavailable profile.
    }

    private const int VkReturn = 0x0D, VkShift = 0x10, VkControl = 0x11, VkMenu = 0x12;

    /// <summary>#755: Ctrl+Shift+Enter, first press only (no Alt, no auto-repeat), as the terminal view's pane shortcut (#532).</summary>
    internal static bool IsMaximizeShortcut(bool keyDown, uint virtualKey, bool repeat, bool ctrl, bool shift, bool alt) =>
        keyDown && virtualKey == VkReturn && !repeat && ctrl && shift && !alt;

    [DllImport("user32.dll")] private static extern short GetKeyState(int virtualKey);

    private static bool IsKeyDown(int virtualKey) => OperatingSystem.IsWindows() && GetKeyState(virtualKey) < 0;

    /// <summary>Maximize this pane, or restore the layout, as its menu item does; then give the page its keyboard back.</summary>
    private void ToggleMaximized(int generation)
    {
        if (generation != _generation || this.FindAncestorOfType<TerminalPaneView>() is not { } pane) return;
        pane.RequestMaximize();
        // The terminal view focuses the pane once laid out (Loaded); return the focus to the page after that.
        Dispatcher.UIThread.Post(() =>
        {
            if (generation != _generation || _controller is null) return;
            try { _controller.MoveFocus(CoreWebView2MoveFocusReason.Programmatic); }
            catch (Exception) { /* The browser process may already have exited. */ }
        }, DispatcherPriority.Background);
    }

    private void Fail(int generation) => Dispatcher.UIThread.Post(() =>
    {
        if (generation == _generation) failed(this);
    });

    private void Resize(object? sender, EventArgs e)
    {
        if (_controller is null || _root is null || this.TransformToVisual(_root) is not { } transform) return;
        var bounds = new Rect(Bounds.Size).TransformToAABB(transform);
        var size = PixelSize.FromSize(bounds.Size, _root.RenderScaling);
        var rect = new System.Drawing.Rectangle(0, 0, size.Width, size.Height);
        try
        {
            if (_controller.Bounds != rect) _controller.Bounds = rect;
        }
        catch (Exception) { Fail(_generation); }
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        ++_generation;
        LayoutUpdated -= Resize;
        if (_root is not null) _root.ScalingChanged -= Resize;
        _root = null;
        try { _controller?.Close(); }
        catch (Exception) { /* The browser process may already have exited. */ }
        _controller = null;
        base.DestroyNativeControlCore(control);
    }
}
