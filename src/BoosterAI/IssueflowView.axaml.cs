using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Web.WebView2.Core;

namespace BoosterAI;

public partial class IssueflowView : UserControl
{
    public IssueflowView()
    {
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
        });
    }
}

/// <summary>Own the WebView2 controller for exactly the lifetime of Avalonia's child HWND.</summary>
internal sealed class IssueflowBrowser(Action<IssueflowBrowser> failed) : NativeControlHost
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
            controller.ZoomFactorChanged += (_, _) =>
            {
                if (generation == _generation) state.RememberZoom(controller.ZoomFactor);
            };
            web.SourceChanged += (_, _) =>
            {
                if (generation == _generation) state.RememberPage(web.Source);
            };
            web.NavigationStarting += (_, e) =>
            {
                e.Cancel = !IssueflowSession.IsDashboard(e.Uri);
                if (!e.Cancel) session.BeginNavigation();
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
                    if (session.Reply(e.Source, web.Source, e.WebMessageAsJson,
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
            web.Navigate(state.StartUrl);
        }
        catch (Exception) { Fail(generation); } // Missing runtime, closed window or unavailable profile.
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
