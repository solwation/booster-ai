using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// #588: menus and popups follow the window zoom. Each popup root opened from a zoomable window (a MenuFlyout and its submenu, a
/// Flyout, a ContextMenu, a ToolTip, a ComboBox list) is drawn at the window's scale, sized to the scaled content, follows a zoom
/// change while open, and the tab header's ⋮ menu in the main window does so too.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class PopupZoomTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-popupzoom").FullName;
    private readonly string _language = Loc.Language;

    public PopupZoomTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    private static void Settle(params TopLevel[] levels)
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            foreach (var l in levels) l.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    /// <summary>
    /// The popup host <paramref name="content"/> is in: a <see cref="PopupRoot"/> on a desktop, an <see cref="OverlayPopupHost"/> in the
    /// window's overlay layer headless (which has no popup windows); both apply their Transform the same way.
    /// </summary>
    private static Control Host(Control content) =>
        (Control?)content.GetVisualAncestors().OfType<OverlayPopupHost>().FirstOrDefault() ?? TopLevel.GetTopLevel(content) as PopupRoot
            ?? throw new InvalidOperationException($"{content.GetType().Name} is not in a popup");

    /// <summary>The scale <paramref name="content"/>'s popup host draws at, and the host's width over its unscaled content's width.</summary>
    private static (double Scale, double Ratio) Zoom(Control content)
    {
        var host = Host(content);
        host.UpdateLayout();
        var child = (Control)((ContentControl)host).Content!;   // the popup's child, laid out unscaled inside the host
        var transform = ((IPopupHost)host).Transform;
        var scale = transform is ScaleTransform t ? t.ScaleX : transform is null ? 1 : double.NaN;
        return (scale, Math.Round(host.Bounds.Width / child.Bounds.Width * 20) / 20);   // to 0.05: layout rounding
    }

    [Fact]
    public void EveryKindOfPopupTakesItsWindowsZoomAndFollowsAChangeWhileOpen()
    {
        var r = UiSession.Run(() =>
        {
            var state = new WindowZoomState(null, 150, auto: false);
            var sub = new MenuItem { Header = "Undermeny", ItemsSource = new[] { new MenuItem { Header = "Djupare" } } };
            var first = new MenuItem { Header = "Rensa" };
            var menuButton = new Button { Content = "⋮", Flyout = new MenuFlyout { ItemsSource = new object[] { first, sub } } };
            var flyoutText = new TextBlock { Text = "En fråga" };
            var flyoutButton = new Button { Content = "?", Flyout = new Flyout { Content = flyoutText } };
            var contextItem = new MenuItem { Header = "Byt namn" };
            var contextTarget = new Border { Width = 80, Height = 20, Background = Brushes.Gray, ContextMenu = new ContextMenu { ItemsSource = new[] { contextItem } } };
            var tipText = new TextBlock { Text = "Ett tips" };
            var tipTarget = new Border { Width = 80, Height = 20, Background = Brushes.Gray };
            ToolTip.SetTip(tipTarget, tipText);
            var box = new ComboBox { ItemsSource = new[] { "Atlas", "Boreal" }, SelectedIndex = 0, Width = 120 };
            var window = new ZoomableWindow
            {
                ZoomState = state, Width = 600, Height = 400,
                Content = new StackPanel { Children = { menuButton, flyoutButton, contextTarget, tipTarget, box } },
            };
            window.Show();
            Settle(window);
            try
            {
                var seen = new Dictionary<string, (double, double)>();
                menuButton.Flyout!.ShowAt(menuButton);
                Settle(window);
                seen["menu"] = Zoom(first);
                sub.IsSubMenuOpen = true;
                Settle(window);
                var deeper = (MenuItem)sub.ItemsSource!.Cast<object>().First();
                seen["submenu"] = Zoom(deeper);
                var menuRoot = TopLevel.GetTopLevel(first)!;
                // Zooming while open rescales the open menu, back to 100 % here; the key is forwarded as before (#403).
                state.Update(100, false);
                Settle(window, menuRoot);
                seen["menu at 100 %"] = Zoom(first);
                state.Update(80, false);
                Settle(window, menuRoot);
                seen["menu at 80 %"] = Zoom(first);
                menuButton.Flyout.Hide();
                state.Update(150, false);
                Settle(window);

                flyoutButton.Flyout!.ShowAt(flyoutButton);
                Settle(window);
                seen["flyout"] = Zoom(flyoutText);
                flyoutButton.Flyout.Hide();

                contextTarget.ContextMenu!.Open(contextTarget);
                Settle(window);
                seen["context menu"] = Zoom(contextItem);
                contextTarget.ContextMenu.Close();

                ToolTip.SetIsOpen(tipTarget, true);
                Settle(window);
                seen["tooltip"] = Zoom(tipText);
                ToolTip.SetIsOpen(tipTarget, false);

                box.IsDropDownOpen = true;
                Settle(window);
                var list = box.GetVisualDescendants().OfType<Popup>().First().Child!;
                seen["dropdown"] = (Math.Round(Host(list).Bounds.Width / box.Bounds.Width, 1), 0);
                box.IsDropDownOpen = false;
                Settle(window);
                return seen;
            }
            finally { window.Close(); }
        });
        Assert.Equal((1.5, 1.5), r["menu"]);
        Assert.Equal((1.5, 1.5), r["submenu"]);          // the window's scale, not the parent menu's scale on top of it
        Assert.Equal((1, 1), r["menu at 100 %"]);
        Assert.Equal((0.8, 0.8), r["menu at 80 %"]);
        Assert.Equal((1.5, 1.5), r["flyout"]);
        Assert.Equal((1.5, 1.5), r["context menu"]);
        Assert.Equal((1.5, 1.5), r["tooltip"]);
        Assert.Equal((1.5, 0), r["dropdown"]);           // the list is at least as wide as the zoomed box
    }

    [Fact]
    public void TheTabHeadersMoreMenuOpensAtTheMainWindowsZoomBelowItsButton()
    {
        var r = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var vm = new MainViewModel(new AppConfig
            {
                MainZoomPercent = 150, MainZoomAuto = false,
                Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Model = "claude-opus-5-5", Enabled = true }],
            });
            var tab = vm.Tabs[0];
            tab.Track = new TabTrack("/s/tab-lib.sh", "/s", "tabAtlas");
            tab.LaunchedAs = tab.ToConfig(forLaunch: true);
            tab.SetState(TabState.Running, null, activity: Activity.Idle);
            tab.RefreshInputState(new TabLog(42, 1, true, null, false, Activity: Activity.Idle) { CliStartAt = 5, MirrorProtocol = TabMirror.Protocol }, DateTime.UtcNow);
            var window = new MainWindow(vm) { Width = 1400, Height = 860 };
            window.Show();
            try
            {
                window.OpenTerminalView(tab, t => new TerminalViewModel(t, () => null));
                for (var i = 0; i < 3; i++) { window.TerminalViewControl.Tick(); Settle(window); }
                var pane = window.TerminalViewControl.PaneViews[0];
                var more = pane.FindControl<Button>("MoreButton")!;
                var at = more.TranslatePoint(new Point(more.Bounds.Width / 2, more.Bounds.Height / 2), window)!.Value;
                window.MouseDown(at, MouseButton.Left);
                window.MouseUp(at, MouseButton.Left);
                Settle(window);
                var item = pane.FindControl<MenuItem>("ClearItem")!;
                var root = TopLevel.GetTopLevel(item)!;
                Settle(window, root);
                var zoom = Zoom(item);
                var scale = window.ZoomScale;
                // Placed at its anchor as at 100 %: just below the ⋮ button, within the window.
                var host = Host(item);
                var button = new Rect(more.TranslatePoint(default, window)!.Value, more.Bounds.Size * scale);
                var menu = new Rect(host.TranslatePoint(default, window)!.Value, host.Bounds.Size);
                // Ctrl+Plus inside the open menu still reaches the window (#403) and the menu follows.
                item.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Add, KeyModifiers = KeyModifiers.Control, Source = item });
                Settle(window, root);
                var after = Zoom(item);
                var percent = vm.MainZoomPercent;
                more.Flyout!.Hide();
                Settle(window);
                return (scale, zoom, after, percent, button, menu, window.Bounds.Size);
            }
            finally { window.Close(); }
        });
        Assert.Equal(1.5, r.scale);
        Assert.InRange(r.menu.Top, r.button.Bottom - 1, r.button.Bottom + 8);
        Assert.True(r.menu.Right <= r.Item7.Width + 0.5 && r.menu.Bottom <= r.Item7.Height + 0.5, $"menu {r.menu} outside {r.Item7}");
        Assert.Equal((1.5, 1.5), r.zoom);
        Assert.Equal(175, r.percent);
        Assert.Equal((1.75, 1.75), r.after);
    }
}
