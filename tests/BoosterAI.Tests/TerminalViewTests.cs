using System.Diagnostics;
using System.Text;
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
/// The embedded terminal view (#367): which clicks open it (the Project cell of a running tab; every show-terminal path while WSL
/// is hidden), what still shows Windows Terminal, closing it, keys and paste reaching the tab's mirror, the size it sets while WSL is
/// hidden and gives back, a tab without a mirror, and a real bs_pty played end to end (late attach, redraw, typing, echo).
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TerminalViewTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-termview").FullName;
    private readonly string _language = Loc.Language;
    private readonly bool _focus = TerminalFocus.Supported, _hider = TerminalHider.Supported;

    private readonly Xunit.Abstractions.ITestOutputHelper _output;

    public TerminalViewTests(Xunit.Abstractions.ITestOutputHelper output)
    {
        _output = output;
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
        TerminalFocus.Supported = true;
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TerminalFocus.Supported = _focus;
        TerminalHider.Supported = _hider;
        TestShell.StopLeftovers(_root);
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>A session whose tab1 has a mirror: a log with mirror-ready and a screen file holding <paramref name="output"/>.</summary>
    private TabSession FakeMirror(string output, int cols = 80, int rows = 24)
    {
        var session = TabSession.Open(Path.Combine(_root, "session"));
        File.WriteAllText(Path.Combine(session.Directory, "tab1.log"), "1 start pid=1 starttime=1\n100 cli-start\n200 mirror-ready protocol=1\n");
        File.WriteAllText(Path.Combine(session.Directory, TabMirror.ScreenFile("tab1")),
            new MirrorHeader("s1", 0, cols, rows, false, null, 0).Format() + output);
        return session;
    }

    private static string? Control(TabSession session) =>
        File.Exists(Path.Combine(session.Directory, TabMirror.ControlFile("tab1"))) ? File.ReadAllText(Path.Combine(session.Directory, TabMirror.ControlFile("tab1"))) : null;

    private static string Keys(string text) => "keys " + Convert.ToBase64String(Encoding.UTF8.GetBytes(text)) + "\n";

    private static Border Row(Window window, TabViewModel tab) =>
        window.GetVisualDescendants().OfType<Border>().Single(b => b.Classes.Contains("row") && b.DataContext == tab);

    private static Point Center(Visual v, Window window) => v.TranslatePoint(new Point(v.Bounds.Width / 2, v.Bounds.Height / 2), window)!.Value;

    private static void Click(Window window, Point at)
    {
        window.MouseMove(at);
        window.MouseDown(at, MouseButton.Left);
        window.MouseUp(at, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Settle(MainWindow window)
    {
        for (var i = 0; i < 4; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.UpdateLayout();
            window.TerminalViewControl.Tick();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
    }

    private T Run<T>(Func<MainWindow, MainViewModel, List<TabViewModel>, T> work, bool hidden = false, TabSession? session = null) => UiSession.Run(() =>
    {
        Loc.Use("sv");
        TerminalHider.Supported = hidden;
        var vm = new MainViewModel(new AppConfig { HideWsl = hidden, Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Enabled = true }, new() { Name = "Boreal", Directory = "/srv/boreal", Enabled = true }] });
        vm.TerminalHider.Find = _ => 0;
        var atlas = vm.Tabs[0];
        atlas.Session = session;
        atlas.Track = session?.Track("tab1") ?? new TabTrack("/s/tab-lib.sh", "/s", "tab1");
        atlas.SetState(TabState.Running, null);
        var window = new MainWindow(vm);
        var shown = new List<TabViewModel>();
        window.TerminalShown += shown.Add;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        try { return work(window, vm, shown); }
        finally { window.Close(); }
    });

    [Fact]
    public void TheProjectCellOpensTheViewAndTheRestOfTheRowStillShowsWindowsTerminal()
    {
        var (opened, shownAfterName, shownAfterBackground, mainVisible, backClosed) = Run((window, vm, shown) =>
        {
            var atlas = vm.Tabs[0];
            var opened = new List<TabViewModel>();
            window.TerminalViewOpened += opened.Add;
            var row = Row(window, atlas);
            var name = row.GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("name") && t.IsEffectivelyVisible);
            Click(window, Center(name, window));
            var afterName = shown.Count;
            var mainVisible = window.FindControl<Grid>("MainPage")!.IsVisible;
            // Back: the button returns to the main page.
            var back = window.TerminalViewControl.FindControl<Button>("BackButton")!;
            Settle(window);
            Click(window, Center(back, window));
            var closed = window.TerminalViewTab is null && window.FindControl<Grid>("MainPage")!.IsVisible;
            // The row's top padding is plain background: Windows Terminal, as before.
            var top = row.TranslatePoint(new Point(name.TranslatePoint(default, row)!.Value.X + 4, 3), window)!.Value;
            Click(window, top);
            // A row that never started has no terminal: its name opens nothing.
            Click(window, Center(Row(window, vm.Tabs[1]).GetVisualDescendants().OfType<TextBlock>().First(t => t.Classes.Contains("name")), window));
            return (opened, afterName, shown.Count, mainVisible, closed);
        });
        Assert.Equal(["Atlas"], opened.Select(t => t.Name));
        Assert.Equal(0, shownAfterName);
        Assert.False(mainVisible);
        Assert.True(backClosed);
        Assert.Equal(1, shownAfterBackground);
    }

    [Fact]
    public void WhileWslIsHiddenEveryShowTerminalPathOpensTheView()
    {
        var (opened, viewTab) = Run((window, vm, shown) =>
        {
            var opened = new List<TabViewModel>();
            window.TerminalViewOpened += opened.Add;
            var row = Row(window, vm.Tabs[0]);
            Click(window, row.TranslatePoint(new Point(row.Bounds.Width - 60, 3), window)!.Value);
            Dispatcher.UIThread.RunJobs();
            return (opened.Count, window.TerminalViewTab?.Name);
        }, hidden: true);
        Assert.Equal(1, opened);
        Assert.Equal("Atlas", viewTab);
    }

    /// <summary>Takes tabN.term as bs_pty does (read, delete) for <paramref name="ms"/> and returns its lines in order.</summary>
    private static List<string> Drain(TabSession session, int ms)
    {
        var lines = new List<string>();
        var path = Path.Combine(session.Directory, TabMirror.ControlFile("tab1"));
        var end = Environment.TickCount64 + ms;
        while (Environment.TickCount64 < end)
        {
            if (File.Exists(path))
            {
                lines.AddRange(File.ReadAllLines(path));
                File.Delete(path);
            }
            Thread.Sleep(5);
        }
        return lines;
    }

    private static string KeyBytes(IEnumerable<string> lines) =>
        string.Concat(lines.Where(l => l.StartsWith("keys ", StringComparison.Ordinal)).Select(l => Encoding.UTF8.GetString(Convert.FromBase64String(l[5..]))));

    [Fact]
    public void KeysPasteAndTheSizeReachTheMirrorAndCtrlShiftWCloses()
    {
        var session = FakeMirror("hello from the agent");
        var (screen, opening, typed, stillOpen, closedByKey, closing) = Run((window, vm, _) =>
        {
            window.OpenTerminalView(vm.Tabs[0]);
            Settle(window);
            var screen = window.TerminalModel!.Emulator.ScreenText();
            // On opening: "alive" (bs_pty polls quickly from now on) and, since WSL is hidden, the size that fits the view.
            var opening = Drain(session, 150);
            window.TerminalViewControl.TerminalCanvas.Focus();
            window.KeyTextInput("hi");
            foreach (var (key, mods, physical) in new[] { (Key.Enter, RawInputModifiers.None, PhysicalKey.Enter), (Key.Escape, RawInputModifiers.None, PhysicalKey.Escape),
                (Key.Tab, RawInputModifiers.None, PhysicalKey.Tab), (Key.C, RawInputModifiers.Control, PhysicalKey.C), (Key.Up, RawInputModifiers.None, PhysicalKey.ArrowUp) })
                window.KeyPress(key, mods, physical, null);
            Dispatcher.UIThread.RunJobs();
            var still = window.TerminalViewTab is not null; // Esc went to the agent; it does not close the view
            var typed = Drain(session, 150);
            window.KeyPress(Key.W, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.W, null);
            Dispatcher.UIThread.RunJobs();
            return (screen, opening, typed, still, window.TerminalViewTab is null, Drain(session, 150));
        }, hidden: true, session: session);
        Assert.StartsWith("hello from the agent", screen);
        Assert.Equal("alive", opening[0]);
        Assert.Matches("^size [0-9]+ [0-9]+$", Assert.Single(opening, l => l.StartsWith("size", StringComparison.Ordinal)));
        Assert.Equal("hi\r\u001b\t\u0003\u001b[A", KeyBytes(typed));
        Assert.True(stillOpen);
        Assert.True(closedByKey);
        // Closing gave the CLI its own size back.
        Assert.Equal(["size release"], closing);
    }

    [Fact]
    public void ATabWithoutAMirrorSaysSoAndOffersWindowsTerminal()
    {
        var (noMirror, hint) = Run((window, vm, _) =>
        {
            window.OpenTerminalView(vm.Tabs[0]);
            Settle(window);
            var view = window.TerminalViewControl;
            var button = view.FindControl<Button>("OpenInTerminal")!;
            return (window.TerminalModel!.NoMirror && button.IsEffectivelyVisible, view.GetVisualDescendants().OfType<TextBlock>()
                .Any(t => t.IsEffectivelyVisible && t.Text == Loc.Get("terminal.nomirror.title")));
        });
        Assert.True(noMirror);
        Assert.True(hint);
    }

    private const string Stub = """
import os, signal, tty, fcntl, termios, struct
keys = b""
def size():
    r, c = struct.unpack("HHHH", fcntl.ioctl(0, termios.TIOCGWINSZ, b"\0" * 8))[:2]
    return c, r
def frame(*_):
    # A full-screen redraw on every size change, as a TUI does.
    c, r = size()
    os.write(1, b"\x1b[2J\x1b[H" + b"frame %dx%d keys=%s\r\n" % (c, r, keys.hex().encode()))
signal.signal(signal.SIGWINCH, frame)
tty.setraw(0)
os.write(1, b"stub-ready\r\n")
while True:
    b = os.read(0, 1024)
    if not b:
        break
    if b == b"!":
        for i in range(12000):
            os.write(1, b"%05d " % i + b"x" * 94 + b"\r\n")
        continue
    keys += b
    os.write(1, b"got:" + b.hex().encode() + b"\r\n")
""";

    /// <summary>
    /// A real bs_pty under script with a stub TUI: a view attached at the start replays the mirror from the CLI's first byte; keys
    /// typed in it reach the CLI and its echo comes back into the view; after 1.2 MB of output a view attached late asks for a redraw
    /// and shows the CLI's whole new frame; while it owns the size the CLI gets the view's size, and closing gives it back. A hangup
    /// of the terminal leaves no process behind.
    /// </summary>
    [Fact]
    public void ARealTabPlaysInTheViewWithLateAttachRedrawAndTyping()
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/script") || !OnPath("python3")) return;
        var session = new TabSession(Path.Combine(_root, "sessions"), DateTime.UtcNow);
        var track = session.NewTrack()!;
        var tab = new TabConfig { Llm = "codex", Directory = session.Directory };
        string In(string name) => Path.Combine(session.Directory, name);
        File.WriteAllText(In("stub.py"), Stub);
        var body = "codex() { python3 " + Launcher.Quote(In("stub.py")) + "\n}\nexport -f codex\n" + Launcher.TabScript(tab, track: track);
        var psi = new ProcessStartInfo("script") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-qefc");
        psi.ArgumentList.Add("stty rows 30 cols 101 && bash --noprofile --norc -ic '" + body.Replace("'", "'\\''") + "'");
        psi.ArgumentList.Add("/dev/null");
        TestShell.Configure(psi, _root);
        using var process = Process.Start(psi)!;
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        bool Until(TerminalViewModel view, Func<bool> done, int ms = 8000)
        {
            var end = Environment.TickCount64 + ms;
            while (Environment.TickCount64 < end) { view.Poll(); if (done()) return true; Thread.Sleep(10); }
            return false;
        }
        try
        {
            Assert.True(SpinWait.SpinUntil(() => session.Mirror(track.Id) is not null, 30000));
            using var first = new TerminalViewModel(null, () => session.Mirror(track.Id));
            Assert.True(Until(first, () => first.Emulator.ScreenText().Contains("stub-ready")), first.Emulator.ScreenText());
            Assert.True(first.IsLive);
            Assert.Equal((101, 30), (first.Emulator.Cols, first.Emulator.Rows));
            // Typing: the keys reach the CLI and its echo is in the view.
            var started = Stopwatch.GetTimestamp();
            first.Send("hi" + TerminalKeys.Enter);
            Assert.True(Until(first, () => first.Emulator.ScreenText().Contains("got:6869")), first.Emulator.ScreenText());
            _output.WriteLine($"typed to echo in the view: {Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0} ms");
            // 1.2 MB of output: the file is cut back, so a view that attaches now cannot replay it and asks for a redraw.
            first.Send("!");
            Assert.True(SpinWait.SpinUntil(() => session.Mirror(track.Id)?.End() is { Offset: > 12000 * 102 } && session.Mirror(track.Id)!.ReadHeader()!.Base > 0, 15000));
            // The first view fell behind the cut: it starts over with a redraw too, and shows the new frame.
            Assert.True(Until(first, () => first.IsLive && first.Emulator.ScreenText().StartsWith("frame 101x30", StringComparison.Ordinal)), first.Emulator.ScreenText());
            using var late = new TerminalViewModel(null, () => session.Mirror(track.Id));
            Assert.True(Until(late, () => late.IsLive && late.Emulator.ScreenText().StartsWith("frame 101x30 keys=6869", StringComparison.Ordinal)), late.Emulator.ScreenText());
            Assert.DoesNotContain("11999", late.Emulator.ScreenText());
            // While it owns the size (WSL hidden), the CLI gets the view's size; closing gives the terminal's own back.
            late.OwnsSize = true;
            late.ViewSize(90, 20);
            Assert.True(Until(late, () => late.Emulator.ScreenText().StartsWith("frame 90x20", StringComparison.Ordinal) && late.Emulator.Cols == 90 && late.Emulator.Rows == 20), late.Emulator.ScreenText());
            Assert.True(session.Mirror(track.Id)!.ReadHeader()!.Held);
            late.Dispose();
            Assert.True(Until(first, () => first.Emulator.ScreenText().Contains("frame 101x30") && first.Emulator.Cols == 101));
            Assert.False(session.Mirror(track.Id)!.ReadHeader()!.Held);

            var shell = session.ReadLog(track.Id)!.Pid!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(Process.Start("kill", ["-HUP", shell])!.WaitForExit(5000));
            process.Kill();
            Assert.True(process.WaitForExit(15000));
            Assert.True(SpinWait.SpinUntil(() => Leftovers(_root).Count == 0, 15000), string.Join(", ", Leftovers(_root)));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }
    }

    private static List<string> Leftovers(string root)
    {
        var found = new List<string>();
        foreach (var dir in Directory.GetDirectories("/proc"))
        {
            try
            {
                var cwd = new DirectoryInfo(Path.Combine(dir, "cwd")).LinkTarget;
                if (cwd == root || cwd?.StartsWith(root + "/", StringComparison.Ordinal) == true)
                    found.Add(Path.GetFileName(dir) + " " + File.ReadAllText(Path.Combine(dir, "cmdline")).Replace('\0', ' ').Trim());
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        return found;
    }

    private static bool OnPath(string exe) =>
        (Environment.GetEnvironmentVariable("PATH") ?? "").Split(':').Any(d => File.Exists(Path.Combine(d, exe)));
}
