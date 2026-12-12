using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#507: one press and release on a button always counts (<see cref="FirstClick"/>), with real pointer input.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class FirstClickTests
{
    private sealed class Scene : IDisposable
    {
        public readonly Button Target = new() { Content = "Target", Width = 120, Height = 30 };
        public readonly Button Opener = new()
        {
            Content = "Opener", Width = 120, Height = 30,
            Flyout = new Flyout { Content = new TextBlock { Text = "menu", Height = 20 }, Placement = PlacementMode.Right },
        };
        public readonly CheckBox Check = new() { Content = "Check", Width = 120, Height = 30 };
        public readonly TextBox Box = new() { Width = 120 };
        public readonly ComboBox Combo = new() { Width = 120, ItemsSource = new[] { "a", "b" } };
        public readonly Border Plain = new() { Width = 120, Height = 30, Background = Avalonia.Media.Brushes.Gray };
        public readonly StackPanel Stack = new() { HorizontalAlignment = HorizontalAlignment.Left, Spacing = 8 };
        public readonly Window Window;
        public int Clicks, PlainPresses;

        public Scene()
        {
            Target.Click += (_, _) => Clicks++;
            Plain.PointerPressed += (_, _) => PlainPresses++;
            Stack.Children.AddRange([Target, Opener, Check, Box, Combo, Plain]);
            Window = new Window { Width = 500, Height = 400, Content = Stack };
            Window.Show();
            Settle();
        }

        public void Settle()
        {
            Dispatcher.UIThread.RunJobs();
            Window.UpdateLayout();
        }

        public Point Centre(Control c) => c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), Window)!.Value;

        /// <summary>Presses and releases on the spot where <paramref name="c"/> is now, with <paramref name="between"/> in the middle.</summary>
        public void Click(Control c, Action? between = null, Vector drift = default)
        {
            var at = Centre(c);
            Window.MouseMove(at);
            Window.MouseDown(at, MouseButton.Left);
            between?.Invoke();
            Settle();
            if (drift != default) Window.MouseMove(at + drift);
            Window.MouseUp(at + drift, MouseButton.Left);
            Settle();
        }

        public void Dispose() => Window.Close();
    }

    private static void Run(Action<Scene> test) => UiSession.Run(() => { using var scene = new Scene(); test(scene); });

    [Fact]
    public void AClickCountsWhenFocusMovesBetweenPressAndRelease() => Run(s =>
    {
        s.Click(s.Target, () => s.Box.Focus());
        Assert.Equal(1, s.Clicks);
        s.Click(s.Check, () => s.Box.Focus());
        Assert.True(s.Check.IsChecked);
    });

    [Fact]
    public void AClickBesideAnOpenFlyoutClosesItAndReachesTheButton() => Run(s =>
    {
        s.Click(s.Opener);
        Assert.True(s.Opener.Flyout!.IsOpen);
        // The closing flyout gives the keyboard back, as the terminal view's flyouts do: both causes in one click.
        s.Opener.Flyout.Closed += (_, _) => Dispatcher.UIThread.Post(() => s.Box.Focus());
        s.Click(s.Target);
        Assert.False(s.Opener.Flyout.IsOpen);
        Assert.Equal(1, s.Clicks);
    });

    [Fact]
    public void AClickBesideAnOpenDropdownClosesItAndReachesTheButton() => Run(s =>
    {
        s.Click(s.Combo);
        Assert.True(s.Combo.IsDropDownOpen);
        s.Click(s.Target);
        Assert.False(s.Combo.IsDropDownOpen);
        Assert.Equal(1, s.Clicks);
        s.Click(s.Opener);
        s.Click(s.Combo);
        Assert.False(s.Opener.Flyout!.IsOpen);
        Assert.True(s.Combo.IsDropDownOpen);
    });

    [Fact]
    public void ASecondClickOnTheOpenerClosesItsPopup() => Run(s =>
    {
        s.Click(s.Opener);
        s.Click(s.Opener);
        Assert.False(s.Opener.Flyout!.IsOpen);
        s.Click(s.Combo);
        s.Click(s.Combo);
        Assert.False(s.Combo.IsDropDownOpen);
    });

    [Fact]
    public void AClickBesideAnOpenPopupDoesNotReachAnythingElse() => Run(s =>
    {
        s.Click(s.Opener);
        s.Click(s.Plain);
        Assert.False(s.Opener.Flyout!.IsOpen);
        Assert.Equal(0, s.PlainPresses);
        s.Click(s.Plain);
        Assert.Equal(1, s.PlainPresses);
    });

    [Fact]
    public void AClickCountsWhenTheLayoutMovesTheButtonUnderAStillPointer() => Run(s =>
    {
        var row = new Border { Height = 60 };
        s.Click(s.Target, () => s.Stack.Children.Insert(0, row));
        Assert.Equal(1, s.Clicks);
        s.Click(s.Check, () => s.Stack.Children.Remove(row));
        Assert.True(s.Check.IsChecked);
    });

    [Fact]
    public void ReleasingOffTheButtonStillCancels() => Run(s =>
    {
        s.Click(s.Target, drift: new Vector(150, 0));
        s.Click(s.Target, () => s.Box.Focus(), drift: new Vector(150, 0));
        s.Click(s.Target, () => s.Target.IsEnabled = false);
        Assert.Equal(0, s.Clicks);
        s.Target.IsEnabled = true;
        s.Click(s.Target);
        Assert.Equal(1, s.Clicks);
    });
}
