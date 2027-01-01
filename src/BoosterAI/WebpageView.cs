using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Web.WebView2.Core;

namespace BoosterAI;

/// <summary>#804: only an explicit Open saves an address. Redirects and link clicks stay local to the browser.</summary>
internal sealed class WebpageView : UserControl
{
    private readonly WebpageState _state;
    private readonly TextBox _address = new() { Watermark = "https://example.com", MinWidth = 0 };
    private readonly TextBlock _status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(8), IsVisible = false };
    private readonly Decorator _host = new();
    private bool _covered;

    internal WebpageView(WebpageState state)
    {
        _state = state;
        AutomationProperties.SetName(_address, Loc.Get("terminal.webpage.address"));
        _address.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            e.Handled = true;
            Submit();
        };
        var open = new Button { Content = Loc.Get("terminal.webpage.open"), VerticalAlignment = VerticalAlignment.Stretch };
        open.Classes.Add("secondary");
        open.Click += (_, _) => Submit();
        var bar = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 6, Margin = new Thickness(6) };
        Grid.SetColumn(open, 1);
        bar.Children.Add(_address);
        bar.Children.Add(open);
        Grid.SetRow(_status, 1);
        Grid.SetRow(_host, 2);
        Content = new Grid { RowDefinitions = new RowDefinitions("Auto,Auto,*"), Children = { bar, _status, _host } };
    }

    internal bool Covered
    {
        get => _covered;
        set
        {
            _covered = value;
            _host.IsVisible = !value;
        }
    }

    internal static string? NormalizeUrl(string? input)
    {
        var text = input?.Trim();
        if (string.IsNullOrEmpty(text) || text.Any(char.IsControl) || text.Contains('\\')
            || !Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https") || uri.Host.Length == 0 || uri.UserInfo.Length != 0)
            return null;
        return uri.AbsoluteUri;
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _state.Changed += ShowAddress;
        ShowAddress();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _state.Changed -= ShowAddress;
        _host.Child = null;
        base.OnDetachedFromVisualTree(e);
    }

    private void Submit()
    {
        if (NormalizeUrl(_address.Text) is not { } url)
        {
            Status("invalid");
            return;
        }
        if (_state.Url == url) ShowAddress(); // Retry even if the saved address has not changed.
        else _state.Open(url);
    }

    private void Status(string? key)
    {
        _status.Text = key is null ? "" : Loc.Get("terminal.webpage." + key);
        _status.IsVisible = key is not null;
    }

    private void ShowAddress()
    {
        _host.Child = null;
        _address.Text = _state.Url;
        if (string.IsNullOrEmpty(_address.Text)) { Status(null); return; }
        var url = _address.Text;
        if (!OperatingSystem.IsWindows() || Screenshot.Active || TopLevel.GetTopLevel(this)?.TryGetPlatformHandle()?.HandleDescriptor != "HWND") { Status("unavailable"); return; }
        Status("loading");
        _host.Child = new Browser(this, url);
    }

    // Separate from the authenticated Issueflow controller, profile and host messaging.
    private sealed class Browser(WebpageView view, string url) : NativeControlHost
    {
        private CoreWebView2Controller? _controller;
        private IPlatformHandle? _native;
        private TopLevel? _root;
        private IReadOnlyList<PixelRect>? _holes;

        protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
        {
            try { base.OnAttachedToVisualTree(e); }
            catch (InvalidOperationException) { Fail(); }
            _root = TopLevel.GetTopLevel(this);
            if (_root is not null) _root.ScalingChanged += Resize;
            LayoutUpdated += Resize;
        }

        protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
        {
            LayoutUpdated -= Resize;
            if (_root is not null) _root.ScalingChanged -= Resize;
            _root = null;
            base.OnDetachedFromVisualTree(e);
        }

        protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
        {
            var child = _native = base.CreateNativeControlCore(parent);
            Dispatcher.UIThread.Post(() => { if (_native == child) _ = StartAsync(child); });
            return child;
        }

        protected override void DestroyNativeControlCore(IPlatformHandle control)
        {
            _native = null;
            _holes = null;
            var controller = _controller;
            _controller = null;
            try { controller?.Close(); }
            catch (Exception) { /* The browser may already have exited. */ }
            base.DestroyNativeControlCore(control);
        }

        private async Task StartAsync(IPlatformHandle child)
        {
            try
            {
                var profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData,
                    Environment.SpecialFolderOption.Create), "BoosterAI", "Webpage");
                var environment = await CoreWebView2Environment.CreateAsync(userDataFolder: profile);
                if (_native != child) return;
                var controller = await environment.CreateCoreWebView2ControllerAsync(child.Handle);
                if (_native != child) { controller.Close(); return; }
                _controller = controller;
                controller.IsVisible = true;
                var web = controller.CoreWebView2;
                web.Settings.AreHostObjectsAllowed = false;
                web.Settings.IsWebMessageEnabled = false;
                web.Settings.IsPasswordAutosaveEnabled = false;
                web.Settings.IsGeneralAutofillEnabled = false;
                web.NavigationStarting += (_, e) => e.Cancel = NormalizeUrl(e.Uri) is null;
                web.NewWindowRequested += (_, e) =>
                {
                    e.Handled = true;
                    if (e.IsUserInitiated && NormalizeUrl(e.Uri) is { } target)
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (_controller != controller) return;
                            try { web.Navigate(target); }
                            catch (Exception) { Fail(); }
                        });
                };
                web.NavigationCompleted += (_, e) =>
                {
                    if (_controller != controller) return;
                    if (e.IsSuccess)
                    {
                        view.Status(null);
                        if (!view._address.IsFocused && NormalizeUrl(web.Source) is { } source) view._address.Text = source;
                    }
                    else if (e.WebErrorStatus != CoreWebView2WebErrorStatus.OperationCanceled) Fail();
                };
                web.ProcessFailed += (_, e) =>
                {
                    if (_controller == controller && e.ProcessFailedKind is CoreWebView2ProcessFailedKind.BrowserProcessExited
                        or CoreWebView2ProcessFailedKind.RenderProcessExited) Fail();
                };
                Resize(null, EventArgs.Empty);
                web.Navigate(url);
            }
            catch (Exception) { if (_native == child) Fail(); }
        }

        private void Fail() => Dispatcher.UIThread.Post(() =>
        {
            if (view._host.Child != this) return;
            view._host.Child = null;
            view.Status("failed");
        });

        private void Resize(object? sender, EventArgs e)
        {
            if (_controller is not { } controller || _native is not { } child || _root is not { } root
                || NativeCutouts.In(this, root) is not { } page) return;
            var size = PixelSize.FromSize(page.Size, root.RenderScaling);
            var rect = new System.Drawing.Rectangle(0, 0, size.Width, size.Height);
            try
            {
                if (controller.Bounds != rect) controller.Bounds = rect;
                var holes = root is IOverNativePages window
                    ? NativeCutouts.Holes(page, window.OverNativePages.Select(v => NativeCutouts.In(v, root)).OfType<Rect>(), root.RenderScaling)
                    : Array.Empty<PixelRect>();
                if (_holes is not null && _holes.SequenceEqual(holes)) return;
                NativeCutouts.Apply(NativeCutouts.GetParent(child.Handle), holes);
                _holes = holes;
            }
            catch (Exception) { Fail(); }
        }
    }
}
