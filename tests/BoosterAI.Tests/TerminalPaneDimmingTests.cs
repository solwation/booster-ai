using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Animation;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Styling;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

[Collection(ConfigFileCollection.Name)]
public sealed class TerminalPaneDimmingTests
{
    private static Point Center(Visual control, Window window) =>
        control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;

    private static void Animate(Window window, int milliseconds = 1250)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            window.InvalidateVisual();
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(8);
        } while (timer.ElapsedMilliseconds < milliseconds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HoverFadesContentWithoutMovingFocusAndClickAndKeyboardStillChoosePane(bool dark)
    {
        UiSession.Run(() =>
        {
            using var vm = new MainViewModel(new AppConfig { Tabs =
            [
                new() { Name = "Atlas", Directory = "/srv/atlas" },
                new() { Name = "Boreal", Directory = "/srv/boreal" },
            ] });
            var tabs = vm.Tabs.ToArray();
            using var first = TerminalViewModel.Sample(tabs[0], false);
            using var second = TerminalViewModel.Sample(tabs[1], false);
            var view = new TerminalView();
            var window = new Window { Width = 1400, Height = 800, Content = view,
                RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light };
            window.Show();
            try
            {
                view.ShowLayout(TerminalLayout.Get("split-h"), "split-h", [first, second], 0, tabs);
                window.UpdateLayout();
                view.FocusTerminal();
                window.MouseMove(new Point(-10, -10));
                Animate(window);
                var active = view.PaneViews[0];
                var inactive = view.PaneViews[1];
                var activeShade = active.FindControl<Border>("InactiveShade")!;
                var inactiveShade = inactive.FindControl<Border>("InactiveShade")!;
                Assert.Equal(0, activeShade.Opacity);
                Assert.Equal(0.12, inactiveShade.Opacity, 3);
                Assert.False(inactiveShade.IsHitTestVisible);
                // Stretch only this test's transitions: loaded headless render passes can exceed 120 ms.
                foreach (var shade in new[] { activeShade, inactiveShade })
                {
                    var transition = Assert.IsType<DoubleTransition>(Assert.Single(shade.Transitions!));
                    Assert.Equal(TimeSpan.FromMilliseconds(120), transition.Duration);
                    shade.Transitions = new Transitions { new DoubleTransition
                        { Property = Visual.OpacityProperty, Duration = TimeSpan.FromSeconds(1) } };
                }
                var keyboard = window.FocusManager!.GetFocusedElement();
                Assert.Same(active.TerminalCanvas, keyboard);

                // Enter through the header: the whole pane previews clearly, without activating it.
                window.MouseMove(Center(inactive.FindControl<ComboBox>("TabSwitch")!, window));
                Animate(window, 150);
                Assert.InRange(inactiveShade.Opacity, 0.001, 0.119);
                Animate(window);
                Assert.Equal(0, inactiveShade.Opacity);
                Assert.Equal(0, view.FocusedPaneIndex);
                Assert.Same(keyboard, window.FocusManager.GetFocusedElement());

                window.MouseMove(new Point(-10, -10));
                Animate(window, 150);
                Assert.InRange(inactiveShade.Opacity, 0.001, 0.119);
                // Reverse mid-transition: never jump to a different endpoint.
                window.MouseMove(Center(inactive.TerminalCanvas, window));
                Assert.InRange(inactiveShade.Opacity, 0.001, 0.119);
                Animate(window);
                Assert.Equal(0, inactiveShade.Opacity);
                window.MouseDown(Center(inactive.TerminalCanvas, window), MouseButton.Left);
                window.MouseUp(Center(inactive.TerminalCanvas, window), MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, view.FocusedPaneIndex);
                Assert.Same(inactive.TerminalCanvas, window.FocusManager.GetFocusedElement());
                window.MouseMove(new Point(-10, -10));
                Animate(window);
                Assert.Equal(0, inactiveShade.Opacity);
                Assert.Equal(0.12, activeShade.Opacity, 3);

                window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Control);
                Animate(window);
                Assert.Equal(0, view.FocusedPaneIndex);
                Assert.Same(active.TerminalCanvas, window.FocusManager.GetFocusedElement());
                Assert.Equal(0, activeShade.Opacity);
                Assert.Equal(0.12, inactiveShade.Opacity, 3);

                // Rebuild the layout; a single pane has no multi-pane focused class, but stays clear.
                view.ShowLayout(TerminalLayout.Single, TerminalLayout.SingleId, [first], 0, tabs);
                window.UpdateLayout();
                Animate(window);
                var single = view.PaneViews.Single();
                Assert.False(single.IsPaneFocused);
                Assert.Equal(0, single.FindControl<Border>("InactiveShade")!.Opacity);
                window.MouseMove(Center(single.TerminalCanvas, window));
                Animate(window);
                window.MouseMove(new Point(-10, -10));
                Animate(window);
                Assert.Equal(0, single.FindControl<Border>("InactiveShade")!.Opacity);
            }
            finally { view.Show(null, []); window.Close(); }
        });
    }
}
