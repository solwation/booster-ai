using System.Diagnostics;
using System.Reflection;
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

    private static readonly TimeSpan ShadeFade = TimeSpan.FromMilliseconds(120);

    // Renders and settles transitions on the global clock; then completes every shade transition on the test clock.
    private static void Animate(Window window, ManualClock? clock = null)
    {
        var timer = Stopwatch.StartNew();
        do
        {
            window.InvalidateVisual();
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(8);
        } while (timer.ElapsedMilliseconds < 1250);
        clock?.Step(ShadeFade);
    }

    /// <summary>
    /// #661: drives the shades' opacity transitions by explicit steps, so a mid-transition state never
    /// depends on how much wall-clock time a loaded machine lets pass between two render passes.
    /// Avalonia 11 keeps its clock types and <c>Animatable.Clock</c> internal (the headless render timer
    /// runs on a Stopwatch), so this reaches them by reflection, like AvaloniaPropertyIdTests does.
    /// A transition counts its time from the first pulse after it starts.
    /// </summary>
    private sealed class ManualClock
    {
        private static readonly Type ClockBase = typeof(Animatable).Assembly.GetType("Avalonia.Animation.ClockBase", throwOnError: true)!;
        private static readonly MethodInfo PulseMethod = ClockBase.GetMethod("Pulse", BindingFlags.Instance | BindingFlags.NonPublic, [typeof(TimeSpan)])
            ?? throw new MissingMethodException(ClockBase.FullName, "Pulse");
        private static readonly AvaloniaProperty ClockProperty = (AvaloniaProperty?)typeof(Animatable)
            .GetField("ClockProperty", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(null)
            ?? throw new MissingFieldException(nameof(Animatable), "ClockProperty");

        private readonly object _clock = Activator.CreateInstance(ClockBase, nonPublic: true)!;
        private TimeSpan _now;

        public void Drive(Animatable target) => target.SetValue(ClockProperty, _clock);

        /// <summary>Anchors transitions started since the last step, then advances them by <paramref name="by"/>.</summary>
        public void Step(TimeSpan by)
        {
            Dispatcher.UIThread.RunJobs();
            PulseMethod.Invoke(_clock, [_now]);
            _now += by;
            PulseMethod.Invoke(_clock, [_now]);
            Dispatcher.UIThread.RunJobs();
        }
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
                // Drive the real 120 ms transitions on a test clock: a loaded render pass can exceed 120 ms of wall time.
                var clock = new ManualClock();
                foreach (var shade in new[] { activeShade, inactiveShade })
                {
                    var transition = Assert.IsType<DoubleTransition>(Assert.Single(shade.Transitions!));
                    Assert.Equal(ShadeFade, transition.Duration);
                    clock.Drive(shade);
                }
                var keyboard = window.FocusManager!.GetFocusedElement();
                Assert.Same(active.TerminalCanvas, keyboard);

                // Enter through the header: the whole pane previews clearly, without activating it.
                window.MouseMove(Center(inactive.FindControl<ComboBox>("TabSwitch")!, window));
                clock.Step(ShadeFade / 2);
                Assert.InRange(inactiveShade.Opacity, 0.001, 0.119);
                Assert.Equal(0.06, inactiveShade.Opacity, 3); // exactly halfway: the test clock, not the render timer, drives it
                Animate(window, clock);
                Assert.Equal(0, inactiveShade.Opacity);
                Assert.Equal(0, view.FocusedPaneIndex);
                Assert.Same(keyboard, window.FocusManager.GetFocusedElement());

                window.MouseMove(new Point(-10, -10));
                clock.Step(ShadeFade / 2);
                Assert.InRange(inactiveShade.Opacity, 0.001, 0.119);
                Assert.Equal(0.06, inactiveShade.Opacity, 3);
                // Reverse mid-transition: never jump to a different endpoint.
                window.MouseMove(Center(inactive.TerminalCanvas, window));
                Assert.InRange(inactiveShade.Opacity, 0.001, 0.119);
                clock.Step(ShadeFade / 2);
                Assert.Equal(0.03, inactiveShade.Opacity, 3); // fades on from where it was
                Animate(window, clock);
                Assert.Equal(0, inactiveShade.Opacity);
                window.MouseDown(Center(inactive.TerminalCanvas, window), MouseButton.Left);
                window.MouseUp(Center(inactive.TerminalCanvas, window), MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, view.FocusedPaneIndex);
                Assert.Same(inactive.TerminalCanvas, window.FocusManager.GetFocusedElement());
                window.MouseMove(new Point(-10, -10));
                Animate(window, clock);
                Assert.Equal(0, inactiveShade.Opacity);
                Assert.Equal(0.12, activeShade.Opacity, 3);

                window.KeyPressQwerty(PhysicalKey.Tab, RawInputModifiers.Control);
                Animate(window, clock);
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
