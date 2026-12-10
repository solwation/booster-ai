using Avalonia;
using Avalonia.Headless;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>The pinned status popup (#290) must not frame its whole content with the focus adorner (a white/black box).</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class StatusPeekFocusTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-peekfocus-" + Guid.NewGuid().ToString("N"));
    private readonly string _language = Loc.Language;

    public StatusPeekFocusTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    [Fact]
    public void PinnedPopupHasNoFocusFrameAroundItsContentAndEscapeRestoresFocus()
    {
        var (adorner, focusedType, restored, open) = UiSession.Run(() =>
        {
            var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Enabled = true }] });
            vm.Tabs[0].SetState(TabState.Running, null);
            var window = new MainWindow(vm);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                var target = window.GetVisualDescendants().OfType<StatusPeekButton>().First(b => b.DataContext == vm.Tabs[0]);
                window.OpenStatusPeekForScreenshot(target, vm.Tabs[0]);
                Dispatcher.UIThread.RunJobs();
                var view = window.GetVisualDescendants().OfType<StatusPeekView>().First();
                var scroll = view.GetVisualDescendants().OfType<ScrollViewer>().First(s => s.Name == "OutputScroll");
                var focus = TopLevel.GetTopLevel(view)!.FocusManager!;
                var focused = focus.GetFocusedElement();
                window.KeyPress(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
                window.KeyRelease(Key.Tab, RawInputModifiers.None, PhysicalKey.Tab, null);
                Assert.Same(view.FindControl<Button>("DetailsButton"), focus.GetFocusedElement());
                view.RaiseEvent(new KeyEventArgs { RoutedEvent = InputElement.KeyDownEvent, Key = Key.Escape });
                Dispatcher.UIThread.RunJobs();
                return (scroll.FocusAdorner, focused?.GetType().Name, TopLevel.GetTopLevel(target)!.FocusManager!.GetFocusedElement() == target,
                    window.GetVisualDescendants().OfType<StatusPeekView>().Any());
            }
            finally { window.Close(); }
        });
        Assert.Null(adorner);
        Assert.Equal("ScrollViewer", focusedType);
        Assert.True(restored);
        Assert.False(open);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void LiveReadingsKeepTheUsageActionUnderThePointer(bool nearBottom, bool tabExits)
    {
        UiSession.Run(() =>
        {
            var tabs = Enumerable.Range(1, nearBottom ? 24 : 1).Select(i => new TabConfig
            {
                Name = $"Atlas {i}", Directory = $"/srv/atlas-{i}", Enabled = true,
            }).ToList();
            var vm = new MainViewModel(new AppConfig { Tabs = tabs });
            var tab = vm.Tabs[^1];
            tab.SetState(TabState.Running, null, activity: Activity.Working);
            var window = new MainWindow(vm) { Width = 1100, Height = 820 };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                var target = window.GetVisualDescendants().OfType<StatusPeekButton>().First(b => b.DataContext == tab);
                target.BringIntoView();
                window.UpdateLayout();
                target.Focus(NavigationMethod.Tab);
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                Dispatcher.UIThread.RunJobs();
                var popup = window.GetVisualDescendants().OfType<StatusPeekView>().First();
                var details = popup.FindControl<Button>("DetailsButton")!;
                Assert.Equal(nearBottom ? Dock.Bottom : Dock.Top, DockPanel.GetDock(popup.FindControl<StackPanel>("Actions")!));
                var root = TopLevel.GetTopLevel(details)!;
                var before = details.TranslatePoint(default, root)!.Value;
                var click = details.TranslatePoint(new Point(details.Bounds.Width / 2, details.Bounds.Height / 2), root)!.Value;
                var clicks = 0;
                details.Click += (_, _) => clicks++;
                // Releasing off the button still cancels the gesture.
                root.MouseMove(click);
                root.MouseDown(click, MouseButton.Left);
                var outside = new Point(click.X + details.Bounds.Width + 6, click.Y);
                root.MouseMove(outside);
                root.MouseUp(outside, MouseButton.Left);
                Assert.Equal(0, clicks);
                Assert.Null(window.UsageDetailTab);

                Assert.False(tab.ShowPeekLoad);
                root.MouseMove(click);
                root.MouseDown(click, MouseButton.Left);
                Assert.True(details.IsPressed);

                var previousWidth = target.Bounds.Width;
                if (tabExits) tab.SetState(TabState.CliExited, 1);
                else tab.SetCpuLevel(CpuLevel.High, 2.8, 1024L * 1024 * 1024);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                if (tabExits) Assert.True(target.Bounds.Width < previousWidth);
                else Assert.True(popup.FindControl<Border>("PeekLoadBar")!.IsEffectivelyVisible);
                var after = details.TranslatePoint(default, root)!.Value;
                // Headless positioning can settle a fractional pixel after the popup opens.
                Assert.InRange(after.X - before.X, -2d, 2d);
                Assert.True(new Rect(after, details.Bounds.Size).Contains(click));
                root.MouseUp(click, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.Same(tab, window.UsageDetailTab);
                Assert.Equal(1, clicks);
            }
            finally { window.Close(); }
        });
    }
}
