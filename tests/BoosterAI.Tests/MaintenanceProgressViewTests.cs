using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

[Collection(ConfigFileCollection.Name)]
public sealed class MaintenanceProgressViewTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FirstClickOrEnterPinsTheNextOperationAfterHover(bool resetFirst)
    {
        WithView((view, progress, window, button, previous) =>
        {
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.True(progress.IsOpen);
            if (resetFirst) progress.Reset();
            progress.Start("Next operation");
            Assert.False(progress.IsOpen);
            previous.Focus();
            window.UpdateLayout();
            var point = button.TranslatePoint(new Point(20, 12), window)!.Value;
            window.MouseMove(point);
            Assert.True(progress.IsOpen);
            Assert.Same(previous, window.FocusManager!.GetFocusedElement());
            if (resetFirst)
            {
                button.Focus(NavigationMethod.Tab);
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
            }
            else
            {
                window.MouseDown(point, MouseButton.Left);
                window.MouseUp(point, MouseButton.Left);
            }
            Assert.True(progress.IsOpen);
            previous.Focus();
            window.MouseMove(new Point(640, 380));
            Assert.True(progress.IsOpen); // Kept open by the explicit pin, even with focus elsewhere.
        });
    }

    [Fact]
    public void ANewDataContextDoesNotInheritThePreviousOperationsPin()
    {
        WithView((view, first, window, button, previous) =>
        {
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.True(first.IsOpen);
            using var next = new MaintenanceProgress();
            next.Start("Another operation");
            view.DataContext = next;
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            previous.Focus();
            var point = button.TranslatePoint(new Point(20, 12), window)!.Value;
            window.MouseMove(point);
            Assert.True(next.IsOpen);
            window.MouseMove(new Point(640, 380));
            Assert.False(next.IsOpen); // A hover on the new context is not pinned by the old context.
            button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
            Assert.True(next.IsOpen);
            window.MouseMove(point);
            window.MouseMove(new Point(640, 380));
            Assert.True(next.IsOpen);
        });
    }

    private static void WithView(Action<MaintenanceProgressView, MaintenanceProgress, Window, Button, TextBox> check)
    {
        var root = Directory.CreateTempSubdirectory("booster-output-repeat-").FullName;
        ConfigStore.UseFile(Path.Combine(root, "config.json"));
        try
        {
            UiSession.Run(() =>
            {
                using var progress = new MaintenanceProgress();
                progress.Start("First operation");
                var view = new MaintenanceProgressView { DataContext = progress };
                var previous = new TextBox { Text = "focus stays here" };
                var window = new Window { Width = 650, Height = 400, Content = new StackPanel { Children = { previous, view } } };
                window.Show();
                try
                {
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    check(view, progress, window, view.FindControl<Button>("OutputButton")!, previous);
                }
                finally { window.Close(); }
            });
        }
        finally { TestFolder.Delete(root); }
    }

    [Fact]
    public void HoverKeepsFocusKeyboardPinsAndEscapeClosesWithoutAWindowOrCommand()
    {
        var root = Path.Combine(Path.GetTempPath(), "booster-output-ui-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root); ConfigStore.UseFile(Path.Combine(root, "config.json"));
        try
        {
            UiSession.Run(() =>
            {
                using var progress = new MaintenanceProgress();
                progress.Start("Package lists"); progress.Append("live output\n", false); progress.Flush();
                var view = new MaintenanceProgressView { DataContext = progress };
                var previous = new TextBox { Text = "focus stays here" };
                var window = new Window { Width = 650, Height = 400, Content = new StackPanel { Children = { previous, view } } };
                window.Show();
                try
                {
                    Dispatcher.UIThread.RunJobs(); window.UpdateLayout(); previous.Focus();
                    var button = view.FindControl<Button>("OutputButton")!;
                    var point = button.TranslatePoint(new Point(20, 12), window)!.Value;
                    window.MouseMove(point); Dispatcher.UIThread.RunJobs();
                    Assert.True(progress.IsOpen); Assert.Same(previous, window.FocusManager!.GetFocusedElement());
                    window.MouseMove(new Point(640, 380)); Assert.False(progress.IsOpen);
                    button.Focus(NavigationMethod.Tab);
                    window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                    window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                    Assert.True(progress.IsOpen);
                    window.MouseMove(point); window.MouseMove(new Point(640, 380)); Assert.True(progress.IsOpen);
                    var scroll = view.FindControl<ScrollViewer>("OutputScroll")!;
                    var output = view.FindControl<SelectableTextBlock>("OutputText")!;
                    Assert.Equal("live output\n", output.Text);
                    progress.Append(string.Concat(Enumerable.Range(0, 100).Select(i => $"line {i}\n")), false);
                    progress.Flush(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                    Assert.True(scroll.Extent.Height > scroll.Viewport.Height);
                    scroll.Offset = new Vector(0, 0); // User scrolls up: new chunks must not pull them back down.
                    progress.Append("a new line\n", false); progress.Flush(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs();
                    Assert.Equal(0, scroll.Offset.Y);
                    scroll.ScrollToEnd();
                    progress.Append("follow this line\n", false); progress.Flush(); window.UpdateLayout(); Dispatcher.UIThread.RunJobs(); window.UpdateLayout();
                    Assert.InRange(scroll.Extent.Height - scroll.Viewport.Height - scroll.Offset.Y, -1, 2);

                    window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                    window.KeyRelease(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                    Assert.False(progress.IsOpen); Assert.Same(button, window.FocusManager.GetFocusedElement());
                    Assert.Equal(180, scroll.MaxHeight);
                }
                finally { window.Close(); }
            });
        }
        finally { TestFolder.Delete(root); }
    }
}
