using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// A tab row's hover preview (#429): which rows and screen parts it draws (<see cref="TerminalThumbnail"/>), what it says instead
/// of an empty, starting or unmirrored screen, and in the main window: hovering a running row's name opens it with the tab's screen
/// and the click hint, it follows the screen while open, closes when the pointer leaves, never opens for a tab without a terminal,
/// gives way to the status popup's own tooltip, and never sets the CLI's size.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TabPreviewTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-preview").FullName;
    private readonly string _language = Loc.Language;
    private readonly bool _focus = TerminalFocus.Supported, _hider = TerminalHider.Supported;

    public TabPreviewTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
        TerminalFocus.Supported = false;
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TerminalFocus.Supported = _focus;
        TerminalHider.Supported = _hider;
        TerminalThumbnail.SampleModels = null;
        TestFolder.Delete(_root);
    }

    private static TerminalEmulator Screen(string text, int cols = 80, int rows = 24)
    {
        var t = new TerminalEmulator(cols, rows, scrollback: 0);
        t.Feed(text);
        return t;
    }

    [Fact]
    public void BlankRowsAboveAndBelowTheContentAreLeftOut()
    {
        var t = Screen("\r\n\r\n  first line\r\n\r\n  last line\r\n\r\n");
        Assert.Equal((2, 3), TerminalThumbnail.ContentRows(t));
        var layout = TerminalThumbnail.Layout(t, 8, 17);
        Assert.Equal(2, layout.First);
        Assert.Equal(3, layout.Count);
        Assert.Equal("  first line\n\n  last line", TerminalThumbnail.Text(t, layout));
    }

    [Fact]
    public void EmptyColumnsAtTheRightAreLeftOutAndANarrowScreenKeepsFullSize()
    {
        var t = Screen("short\r\nlonger line here", cols: 120);
        var layout = TerminalThumbnail.Layout(t, 8, 17);
        Assert.Equal(16, layout.Cols);
        Assert.Equal(1, layout.Scale);
    }

    [Fact]
    public void AColouredBackgroundCountsAsContent()
    {
        // A diff line padded with its background colour (no text after "x").
        var t = Screen("x\u001b[48;2;34;92;43m          \u001b[0m");
        Assert.Equal(11, TerminalThumbnail.UsedCols(t.Line(0)));
        Assert.False(TerminalThumbnail.IsBlank(t.Line(0)));
        Assert.True(TerminalThumbnail.IsBlank(t.Line(1)));
    }

    [Fact]
    public void AWideScreenIsScaledDownButNeverBelowTheReadableMinimum()
    {
        var wide = Screen(new string('a', 100), cols: 100);
        var fit = TerminalThumbnail.Layout(wide, 8, 17, maxWidth: 640);
        Assert.Equal(640.0 / 800, fit.Scale, 3);
        var huge = Screen(new string('a', 250), cols: 250);
        Assert.Equal(TerminalThumbnail.MinScale, TerminalThumbnail.Layout(huge, 8, 17, maxWidth: 640).Scale, 3);
    }

    [Fact]
    public void ATallScreenKeepsItsLatestRows()
    {
        var t = Screen(string.Join("\r\n", Enumerable.Range(1, 40).Select(i => "line " + i)), rows: 40);
        var layout = TerminalThumbnail.Layout(t, 8, 10, maxWidth: 640, maxHeight: 100);
        Assert.Equal(10, layout.Count);
        Assert.Equal(30, layout.First);
        Assert.EndsWith("line 40", TerminalThumbnail.Text(t, layout));
        Assert.StartsWith("line 31", TerminalThumbnail.Text(t, layout));
    }

    [Fact]
    public void ABlankScreenHasNothingToDraw()
    {
        Assert.True(TerminalThumbnail.Layout(new TerminalEmulator(80, 24), 8, 17).IsEmpty);
        Assert.Equal((0, 0), TerminalThumbnail.ContentRows(Screen("   \r\n\u001b[8mhidden\u001b[0m")));
    }

    [Fact]
    public void ThePlaceholderSaysWhyThereIsNoScreen() => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Enabled = true }] });
        var tab = vm.Tabs[0];
        Assert.Equal(Loc.Get("terminal.loading.starting"), TerminalThumbnail.Placeholder(TerminalViewModel.Sample(tab, noMirror: false, loading: "starting"), false));
        Assert.Equal(Loc.Get("tab.preview.nomirror"), TerminalThumbnail.Placeholder(TerminalViewModel.Sample(tab, noMirror: true), false));
        Assert.Equal(Loc.Get("tab.preview.empty"), TerminalThumbnail.Placeholder(TerminalViewModel.Sample(tab, noMirror: false, recording: []), false));
        Assert.Null(TerminalThumbnail.Placeholder(TerminalViewModel.Sample(tab, noMirror: false), true));
        // Before its first look a real model has no mirror yet: it says it is fetching the screen, never an error.
        Assert.Equal(Loc.Get("terminal.waiting"), TerminalThumbnail.Placeholder(new TerminalViewModel(tab, () => null), false));
        return 0;
    });

    // ---- In the main window ----

    private TabSession FakeMirror(string output)
    {
        var session = TabSession.Open(Path.Combine(_root, "session"));
        File.WriteAllText(Path.Combine(session.Directory, "tab1.log"), "1 start pid=1 starttime=1\n100 cli-start\n200 mirror-ready protocol=1\n");
        File.WriteAllText(Path.Combine(session.Directory, TabMirror.ScreenFile("tab1")), new MirrorHeader("s1", 0, 80, 24, false, null, 0).Format() + output);
        return session;
    }

    private static void Settle(Window window, int rounds = 4)
    {
        for (var i = 0; i < rounds; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private static Border Row(Window window, TabViewModel tab) =>
        window.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("row") && b.DataContext == tab);

    private static Point Center(Visual v, Window window) => v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), window)!.Value;

    private static TabPreviewView Preview(Border row) => (TabPreviewView)((ToolTip)ToolTip.GetTip(row)!).Content!;

    private T Run<T>(TabSession session, Func<MainWindow, MainViewModel, T> work) => UiSession.Run(() =>
    {
        Loc.Use("sv");
        TerminalHider.Supported = false;
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Enabled = true }, new() { Name = "Boreal", Directory = "/srv/boreal", Enabled = true }] });
        var atlas = vm.Tabs[0];
        atlas.Session = session;
        atlas.Track = session.Track("tab1");
        atlas.SetState(TabState.Running, null);
        var window = new MainWindow(vm);
        window.Show();
        Settle(window);
        try { return work(window, vm); }
        finally { window.Close(); }
    });

    [Fact]
    public void HoveringARunningRowsNameShowsItsScreenAndTheClickHint()
    {
        var session = FakeMirror("$ dotnet test\r\nPassed! 128 tests\r\n");
        var (open, text, hint, hand, nameTip, followed, closed, control) = Run(session, (window, vm) =>
        {
            var atlas = vm.Tabs[0];
            var row = Row(window, atlas);
            var name = row.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("name") && t.IsEffectivelyVisible);
            // A headless window runs no tooltip timer: without the delay the pointer opens it at once, as the real one does after 0.5 s.
            ToolTip.SetShowDelay(row, 0);
            window.MouseMove(Center(name, window));
            for (var i = 0; i < 20 && !ToolTip.GetIsOpen(row); i++) { Thread.Sleep(50); Settle(window, 1); }
            var open = ToolTip.GetIsOpen(row);
            var view = Preview(row);
            Settle(window);
            var text = view.ScreenText;
            var hint = view.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == Loc.Get("tab.preview.open") && t.IsEffectivelyVisible);
            var cell = row.GetVisualDescendants().OfType<Grid>().First(g => g.Classes.Contains("project-cell"));
            var hand = cell.Cursor is not null && row.Classes.Contains("opens-terminal");
            // More output while the preview is open: it follows.
            File.AppendAllText(Path.Combine(session.Directory, TabMirror.ScreenFile("tab1")), "$ git push\r\n");
            view.Refresh();
            var followed = view.ScreenText;
            // The pointer leaves the row: the preview closes.
            window.MouseMove(new Point(5, window.Bounds.Height - 5));
            Settle(window);
            var control = File.Exists(Path.Combine(session.Directory, TabMirror.ControlFile("tab1")))
                ? File.ReadAllText(Path.Combine(session.Directory, TabMirror.ControlFile("tab1"))) : "";
            return (open, text, hint, hand, ToolTip.GetTip(name), followed, !ToolTip.GetIsOpen(row), control);
        });
        Assert.True(open);
        Assert.Equal("$ dotnet test\nPassed! 128 tests", text);
        Assert.True(hint);
        Assert.True(hand);
        Assert.Null(nameTip);
        Assert.EndsWith("$ git push", followed);
        Assert.True(closed);
        // Read-only: no size, no keys (an "alive" line keeps bs_pty quick, as every open view writes).
        Assert.DoesNotContain("size", control);
        Assert.DoesNotContain("keys", control);
    }

    [Fact]
    public void ARowWithoutATerminalOrBeingRenamedShowsNoPreview()
    {
        var session = FakeMirror("hello\r\n");
        var (boreal, borealTip, renaming, atlasAllowed) = Run(session, (window, vm) =>
        {
            var boreal = Row(window, vm.Tabs[1]);
            ToolTip.SetIsOpen(boreal, true);
            Settle(window);
            var borealOpen = ToolTip.GetIsOpen(boreal);
            var borealName = boreal.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("name") && t.IsEffectivelyVisible);
            var atlasRow = Row(window, vm.Tabs[0]);
            var allowed = window.PreviewAllowed(atlasRow);
            window.BeginRename(vm.Tabs[0]);
            Settle(window);
            var renaming = window.PreviewAllowed(atlasRow);
            return (borealOpen, ToolTip.GetTip(borealName), renaming, allowed);
        });
        Assert.False(boreal);
        // A row without a terminal keeps the folder as its name's tooltip.
        Assert.Equal("/srv/boreal", borealTip);
        Assert.False(renaming);
        Assert.True(atlasAllowed);
    }

    [Fact]
    public void TheStatusPopupKeepsItsOwnTooltip()
    {
        var session = FakeMirror("hello\r\n");
        var (statusHost, rowOpen) = Run(session, (window, vm) =>
        {
            var row = Row(window, vm.Tabs[0]);
            var status = row.GetVisualDescendants().OfType<StatusPeekButton>().First(b => b.IsEffectivelyVisible);
            ToolTip.SetShowDelay(status, 0);
            ToolTip.SetShowDelay(row, 0);
            window.MouseMove(Center(status, window));
            for (var i = 0; i < 20 && !ToolTip.GetIsOpen(status); i++) { Thread.Sleep(50); Settle(window, 1); }
            return (ToolTip.GetIsOpen(status), ToolTip.GetIsOpen(row));
        });
        Assert.True(statusHost);
        Assert.False(rowOpen);
    }

    [Fact]
    public void ATabThatHasWrittenNothingYetShowsAMessageWithoutErrors()
    {
        var session = FakeMirror("");
        var (placeholder, text) = Run(session, (window, vm) =>
        {
            var row = Row(window, vm.Tabs[0]);
            ToolTip.SetIsOpen(row, true);
            Settle(window);
            var view = Preview(row);
            view.Refresh();
            Settle(window);
            return (view.PlaceholderText, view.ScreenText);
        });
        Assert.Equal(Loc.Get("tab.preview.empty"), placeholder);
        Assert.Equal("", text);
    }
}
