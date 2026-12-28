using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#792: Ctrl+click opens local paths that exist, and never starts a program or touches a network path.</summary>
public sealed class TerminalPathsTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-paths").FullName;

    public TerminalPathsTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "docs", "my images"));
        Directory.CreateDirectory(Path.Combine(_root, "app", "[id]"));
        foreach (var f in new[] { "README.md", "run.sh", "docs/a.png", "docs/my images/b c.png", "app/[id]/page.tsx" }) File.WriteAllText(Path.Combine(_root, f), "x");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private TerminalPaths Paths() => new(p => TerminalPaths.ToLocal(p, _root, "Ubuntu", null));

    private static async Task<string?> LinkAt(TerminalPaths paths, string printed, string on, int cols = 400)
    {
        var t = new TerminalEmulator(cols, 40);
        t.Feed(printed);
        var hit = printed.IndexOf(on, StringComparison.Ordinal) + on.Length / 2;
        TerminalLink.At(t, hit / cols, hit % cols, paths);
        await paths.Checking;
        var target = TerminalLink.At(t, hit / cols, hit % cols, paths);
        // What is marked is exactly what a click opens.
        var spans = TerminalLink.Visible(t, 0, t.Rows, paths);
        await paths.Checking;
        spans = TerminalLink.Visible(t, 0, t.Rows, paths);
        for (var i = 0; i < printed.Length; i++) Assert.Equal(TerminalLink.At(t, i / cols, i % cols, paths), TerminalLink.In(spans, i / cols, i % cols));
        return target?[TerminalPaths.Prefix.Length..];
    }

    [Theory]
    [InlineData("Saved docs/a.png.", "docs/a.png", "docs/a.png")]
    [InlineData("Saved ./docs/a.png:12:5", "./docs/a.png", "docs/a.png")]
    [InlineData("[shot](docs/a.png), next", "docs/a.png", "docs/a.png")]
    [InlineData("out=docs/a.png", "docs/a.png", "docs/a.png")]
    [InlineData("@docs/a.png", "docs/a.png", "docs/a.png")]
    [InlineData("see README.md#L12", "README.md", "README.md")]
    [InlineData("see \"docs/my images/b c.png\" now", "images/b c", "docs/my images/b c.png")]
    [InlineData("see `docs/my images`", "my images", "docs/my images")]
    [InlineData("\"look at docs/a.png\"", "docs/a.png", "docs/a.png")]
    [InlineData("edit app/[id]/page.tsx:3", "[id]", "app/[id]/page.tsx")]
    [InlineData("folder docs/", "docs/", "docs/")]
    public async Task PrintedPathsInTheTabsFolderAreFound(string printed, string on, string expected)
    {
        Assert.Equal(Path.GetFullPath(Path.Combine(_root, expected)), await LinkAt(Paths(), printed, on));
        Assert.Equal(Path.GetFullPath(Path.Combine(_root, expected)), await LinkAt(Paths(), printed, on, cols: 12));
    }

    [Theory]
    [InlineData("docs/missing.png", "missing")]
    [InlineData("and/or", "and")]
    [InlineData("a / b .. ~ .", "/")]
    [InlineData("ftp://docs/a.png", "docs/a")]
    [InlineData("https://example.com/docs/a.png", "nothing")]
    [InlineData("docs", "docs")]
    public async Task OtherTextIsNoPath(string printed, string on)
    {
        if (on == "nothing") { Assert.Equal(printed, TerminalLink.At(Fed(printed), 0, 20, Paths())); return; }
        Assert.Null(await LinkAt(Paths(), printed, on));
    }

    private static TerminalEmulator Fed(string text) { var t = new TerminalEmulator(400, 5); t.Feed(text); return t; }

    [LinuxFact]
    public async Task AbsolutePathsAndFileHyperlinksWork()
    {
        var png = Path.Combine(_root, "docs/a.png");
        Assert.Equal(png, await LinkAt(Paths(), $"Wrote {png}!", png));
        var spaced = Path.Combine(_root, "docs/my images/b c.png");
        Assert.Equal(spaced, TerminalPaths.ToLocal(new Uri(spaced).AbsoluteUri, "/", "Ubuntu", null));
        Assert.Null(TerminalPaths.ToLocal("file://evil.example" + png, "/", "Ubuntu", null));
        var paths = Paths();
        var t = Fed("\u001b]8;;file://" + png + "\u0007picture\u001b]8;;\u0007");
        Assert.Null(TerminalLink.At(t, 0, 1, paths));
        await paths.Checking;
        Assert.Equal(TerminalPaths.Prefix + png, TerminalLink.At(t, 0, 1, paths));
        Assert.Null(TerminalLink.At(t, 0, 1));
    }

    [Theory]
    [InlineData(@"\\evil\share\a.png")]
    [InlineData(@"\\?\C:\a.png")]
    [InlineData(@"\\.\pipe\x")]
    [InlineData("file://evil/share/a.png")]
    public void NetworkAndDevicePathsAreNeverLookedUp(string printed) => Assert.Null(TerminalPaths.ToLocal(printed, _root, "Ubuntu", null));

    [Theory]
    [InlineData(@"C:\a\b.png", true)]
    [InlineData(@"\\wsl.localhost\Ubuntu\home\a.png", true)]
    [InlineData(@"\\wsl$\Ubuntu\home", true)]
    [InlineData(@"\\server\share\a.png", false)]
    [InlineData(@"\\wsl.localhost.evil\x\a.png", false)]
    [InlineData(@"\\?\UNC\server\x", false)]
    [InlineData(@"C:\a.txt:hidden.exe", false)]
    [InlineData("C:a.png", false)]
    public void OnlyDrivesAndWslAreThisComputerOnWindows(string path, bool expected) => Assert.Equal(expected, TerminalPaths.IsOnThisComputer(path, windows: true));

    [Theory]
    [InlineData("a.png", "OpenFile")]
    [InlineData("A.PNG", "OpenFile")]
    [InlineData("a.pdf", "OpenFile")]
    [InlineData("a.exe", "ShowInFolder")]
    [InlineData("a.png.lnk", "ShowInFolder")]
    [InlineData("a.js", "ShowInFolder")]
    [InlineData("a.py", "ShowInFolder")]
    [InlineData("a.hta", "ShowInFolder")]
    [InlineData("a.desktop", "ShowInFolder")]
    [InlineData("run", "ShowInFolder")]
    public void OnlyViewedKindsOpenInTheirProgram(string name, string expected)
    {
        Assert.Equal(expected, TerminalPaths.ActionFor("/x/" + name, false, false).ToString());
        Assert.Equal("OpenFolder", TerminalPaths.ActionFor("/x/folder", true, true).ToString());
        Assert.Equal("ShowInFolder", TerminalPaths.ActionFor("/x/Tool.app", true, true).ToString());
    }

    [Fact]
    public void AScriptIsNeverStartedAndAMissingFileIsReported()
    {
        var started = new List<ProcessStartInfo>();
        Process? Start(ProcessStartInfo psi) { started.Add(psi); return null; }
        Assert.True(TerminalPaths.Open(Path.Combine(_root, "run.sh"), Start));
        Assert.False(started[0].UseShellExecute);
        Assert.Contains(started[0].FileName, new[] { "explorer.exe", "open", "xdg-open" });
        if (OperatingSystem.IsLinux()) Assert.Equal([_root], started[0].ArgumentList);
        Assert.False(TerminalPaths.Open(Path.Combine(_root, "gone.png"), Start));
        Assert.Single(started);
        // No program for images: shown in its folder.
        Assert.True(TerminalPaths.Open(Path.Combine(_root, "docs", "a.png"), psi => psi.UseShellExecute ? throw new Win32Exception() : Start(psi)));
        Assert.Equal(2, started.Count);
    }

    [Fact]
    public async Task TheMarkComesWhenTheCheckIsDoneAndCtrlClickOpens() => await UiSession.RunAsync(async () =>
    {
        var gate = new TaskCompletionSource();
        using var model = new TerminalViewModel(null, () => null)
        {
            Paths = new(p => p == "docs/a.png" ? "/x/docs/a.png" : null, _ => { gate.Task.Wait(); return true; })
        };
        model.Emulator.Feed("saved docs/a.png");
        var (opened, web) = (new List<string>(), new List<string>());
        var canvas = new TerminalCanvas { Model = model, OpenPath = opened.Add, OpenLink = u => { web.Add(u); return true; } };
        var window = new Window { Width = 900, Height = 500, Content = canvas };
        window.Show();
        try
        {
            window.UpdateLayout();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            var (w, h) = TerminalCanvas.BaseCellMetrics();
            var at = new Point(w * 8.5, h / 2);
            window.MouseMove(at, RawInputModifiers.Control);
            Assert.Empty(canvas.LinkMarks().Links); // still checking, and the window is not held up
            gate.SetResult();
            for (var i = 0; i < 200 && canvas.CursorKind != StandardCursorType.Hand; i++) { await Task.Delay(10); Dispatcher.UIThread.RunJobs(); }
            Assert.Equal(StandardCursorType.Hand, canvas.CursorKind);
            Assert.Equal(new LinkSpan(0, 6, 16, TerminalPaths.Prefix + "/x/docs/a.png"), Assert.Single(canvas.LinkMarks().Links));
            void Click(RawInputModifiers mods) { window.MouseDown(at, MouseButton.Left, mods); window.MouseUp(at, MouseButton.Left, mods); }
            Click(RawInputModifiers.None);
            Assert.Empty(opened);
            Click(RawInputModifiers.Control);
            Assert.Equal(["/x/docs/a.png"], opened);
            Assert.Empty(web);
        }
        finally { window.Close(); }
    });
}
