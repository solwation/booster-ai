using System.Text;
using Avalonia;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media.Imaging;
using Avalonia.Headless;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// Pasting in the terminal view (#396): text wins over an image, an image alone goes to the agent its way (claude and codex: their
/// Ctrl+V; agy: the path of a saved PNG; the others: nothing, and a notice says why), and the saved images go when the tab closes.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class ClipboardPasteTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-paste").FullName;
    private readonly string _language = Loc.Language;
    private readonly bool _hider = TerminalHider.Supported, _focus = TerminalFocus.Supported;

    public ClipboardPasteTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TerminalHider.Supported = _hider;
        TerminalFocus.Supported = _focus;
        TestFolder.Delete(_root);
    }

    [Theory]
    [InlineData("text", false, PasteKind.Text)]
    [InlineData("text", true, PasteKind.Text)]
    [InlineData(null, true, PasteKind.Image)]
    [InlineData("", true, PasteKind.Image)]
    [InlineData(null, false, PasteKind.Nothing)]
    [InlineData("", false, PasteKind.Nothing)]
    public void TextWinsAndAnImageOnlyCountsWithoutText(string? text, bool image, PasteKind expected) =>
        Assert.Equal(expected, ClipboardPaste.Decide(text, image));

    [Fact]
    public async Task AFailingClipboardAccessIsReportedInsteadOfEscaping()
    {
        string? message = null;
        var ok = await ClipboardPaste.TryAsync(() => throw new InvalidOperationException("locked"), m => message = m);
        Assert.False(ok);
        Assert.Equal(Loc.Format("clipboard.failed", "locked"), message);
        Assert.Contains("locked", message);

        message = null;
        Assert.True(await ClipboardPaste.TryAsync(() => Task.CompletedTask, m => message = m));
        Assert.Null(message);

        await Assert.ThrowsAsync<OutOfMemoryException>(() => ClipboardPaste.TryAsync(() => throw new OutOfMemoryException(), _ => { }));
    }

    [Fact]
    public void EveryAgentHasAWayOrNone()
    {
        var ways = Catalog.Llms.ToDictionary(l => l, ClipboardPaste.For);
        Assert.Equal(ImagePaste.Key, ways["claude"]);
        Assert.Equal(ImagePaste.Key, ways["codex"]);
        Assert.Equal(ImagePaste.Path, ways["agy"]);
        Assert.All(new[] { "aider", "interpreter", "openhands", Catalog.ShellOnly }, l => Assert.Equal(ImagePaste.Unsupported, ways[l]));
        Assert.Equal(ImagePaste.Unsupported, ClipboardPaste.For(null));
        Assert.Equal("\u0016", ClipboardPaste.PasteKey);
    }

    [Theory]
    [InlineData("/mnt/c/Users/me/AppData/Local/BoosterAI/sessions/20261207-120000/tab1.paste/clip-1.png", "/mnt/c/Users/me/AppData/Local/BoosterAI/sessions/20261207-120000/tab1.paste/clip-1.png")]
    [InlineData("/mnt/c/Users/Anna Berg/x/clip.png", "'/mnt/c/Users/Anna Berg/x/clip.png'")]
    [InlineData("/home/o'neil/clip.png", "'/home/o'\\''neil/clip.png'")]
    public void APathIsQuotedOnlyWhenItMustBe(string path, string expected) => Assert.Equal(expected, ClipboardPaste.PathText(path));

    [Fact]
    public void SaveWritesANewFileAndLeavesNothingWhenItFails()
    {
        var folder = ClipboardPaste.Folder(_root, "tab1");
        var now = new DateTime(2026, 12, 7, 12, 0, 0);
        var first = ClipboardPaste.Save(folder, s => s.Write([1, 2, 3]), now);
        var second = ClipboardPaste.Save(folder, s => s.Write([4]), now);
        Assert.NotNull(first);
        Assert.NotNull(second);
        Assert.NotEqual(first, second);
        Assert.Equal([1, 2, 3], File.ReadAllBytes(first!));
        Assert.Null(ClipboardPaste.Save(folder, _ => throw new InvalidOperationException("no image"), now.AddSeconds(1)));
        Assert.Null(ClipboardPaste.Save(folder, _ => { }, now.AddSeconds(2)));
        Assert.Equal(2, Directory.GetFiles(folder).Length);
        ClipboardPaste.Delete(_root, "tab1");
        Assert.False(Directory.Exists(folder));
        ClipboardPaste.Delete(_root, "tab1"); // nothing left: no error
    }

    /// <summary>A session whose tab1 has a mirror whose CLI turned bracketed paste on.</summary>
    private TabSession FakeMirror()
    {
        var session = TabSession.Open(Path.Combine(_root, "session"));
        File.WriteAllText(Path.Combine(session.Directory, "tab1.log"), "1 start pid=1 starttime=1\n100 cli-start\n200 mirror-ready protocol=1\n");
        File.WriteAllText(Path.Combine(session.Directory, TabMirror.ScreenFile("tab1")),
            new MirrorHeader("s1", 0, 80, 24, false, null, 0).Format() + "\u001b[?2004h> ");
        return session;
    }

    /// <summary>Everything typed into tab1 so far (tabN.term taken as bs_pty does).</summary>
    private static string Typed(TabSession session, TabMirror? mirror = null)
    {
        var path = Path.Combine(session.Directory, TabMirror.ControlFile("tab1"));
        var keys = new StringBuilder();
        var end = Environment.TickCount64 + (mirror is null ? 150 : 5000);
        while (Environment.TickCount64 < end)
        {
            if (ControlFileTaker.Take(path) is { } taken)
                foreach (var l in taken.Where(l => l.StartsWith("keys ", StringComparison.Ordinal)))
                    keys.Append(Encoding.UTF8.GetString(Convert.FromBase64String(l[5..])));
            // A model test owns its mirror: drain queued keys after taking the preceding control file,
            // without relying on the retry timer getting a thread within 150 ms (#545).
            if (mirror?.Flush() == true && !File.Exists(path)) return keys.ToString();
            Thread.Sleep(5);
        }
        Assert.True(mirror is null, "The mirror's queued controls did not drain.");
        return keys.ToString();
    }

    private static readonly byte[] Png = [0x89, (byte)'P', (byte)'N', (byte)'G'];

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    public void ClaudeAndCodexGetTheirPasteKey(string llm)
    {
        var session = FakeMirror();
        using var mirror = session.Mirror("tab1")!;
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = "Atlas", Llm = llm }] });
        var folder = Path.Combine(_root, "paste");
        using var model = new TerminalViewModel(vm.Tabs[0], () => mirror, pasteFolder: () => folder);
        model.Poll();
        var written = false;
        Assert.True(model.PasteImage(_ => written = true));
        Assert.Equal("\u0016", Typed(session, mirror));
        Assert.False(written);
        Assert.False(Directory.Exists(folder));
        Assert.False(model.HasPasteNotice);
    }

    [Fact]
    public void AgyGetsThePathOfASavedPng()
    {
        var session = FakeMirror();
        using var mirror = session.Mirror("tab1")!;
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = "Atlas", Llm = "agy" }] });
        var folder = Path.Combine(_root, "paste");
        using var model = new TerminalViewModel(vm.Tabs[0], () => mirror, pasteFolder: () => folder);
        model.Poll();
        Assert.True(model.Emulator.BracketedPaste);
        Assert.True(model.PasteImage(s => s.Write(Png)));
        var file = Assert.Single(Directory.GetFiles(folder));
        Assert.Equal(Png, File.ReadAllBytes(file));
        Assert.EndsWith(".png", file);
        // The agent runs in WSL: on Windows the saved file's path is typed as WSL sees it (/mnt/c/...).
        var typedPath = OperatingSystem.IsWindows() ? PathMapping.ToWslPath(file) : file;
        Assert.Equal(TerminalKeys.PasteStart + ClipboardPaste.PathText(typedPath) + TerminalKeys.PasteEnd, Typed(session, mirror));
        Assert.False(model.HasPasteNotice);

        // An image that could not be read or saved: nothing typed, and the notice says so.
        Assert.False(model.PasteImage(null));
        Assert.Equal("", Typed(session, mirror));
        Assert.Equal(Loc.Get("terminal.paste.failed"), model.PasteNotice);
        Assert.Single(Directory.GetFiles(folder));
    }

    [Theory]
    [InlineData("aider")]
    [InlineData("interpreter")]
    [InlineData("openhands")]
    [InlineData(Catalog.ShellOnly)]
    public void AnAgentWithoutImagesGetsNothingAndTheViewSaysWhy(string llm)
    {
        var session = FakeMirror();
        using var mirror = session.Mirror("tab1")!;
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = "Atlas", Llm = llm }] });
        var now = 10_000L;
        var folder = Path.Combine(_root, "paste");
        using var model = new TerminalViewModel(vm.Tabs[0], () => mirror, () => now, () => folder);
        model.Poll();
        Assert.False(model.HasPasteNotice);
        Assert.False(model.PasteImage(s => s.Write(Png)));
        Assert.Equal("", Typed(session, mirror));
        Assert.False(Directory.Exists(folder));
        Assert.Equal(Loc.Format("terminal.paste.unsupported", model.AgentName), model.PasteNotice);
        Assert.Contains(model.AgentName, model.PasteNotice);
        Assert.True(model.HasPasteNotice);
        // The notice clears after NoticeTime.
        now += (long)TerminalViewModel.NoticeTime.TotalMilliseconds - 1;
        model.Poll();
        Assert.True(model.HasPasteNotice);
        now += 1;
        model.Poll();
        Assert.False(model.HasPasteNotice);
        Assert.Null(model.PasteNotice);
    }

    [Fact]
    public void BothLanguagesExplain()
    {
        foreach (var lang in new[] { "sv", "en" })
        {
            Loc.Use(lang);
            Assert.Contains("aider", Loc.Format("terminal.paste.unsupported", "aider"));
            Assert.False(string.IsNullOrWhiteSpace(Loc.Get("terminal.paste.failed")));
            Assert.NotEqual("terminal.paste.failed", Loc.Get("terminal.paste.failed"));
        }
    }

    [Fact]
    public void AClosedTabsImagesAreRemoved()
    {
        var session = TabSession.Open(Path.Combine(_root, "session"));
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = "Atlas", Llm = "agy" }] });
        var tab = vm.Tabs[0];
        tab.Session = session;
        tab.Track = session.Track("tab1") ?? new TabTrack("/s/tab-lib.sh", "/s", "tab1");
        tab.SetState(TabState.Running, null);
        var folder = ClipboardPaste.Folder(session.Directory, "tab1");
        Assert.NotNull(ClipboardPaste.Save(folder, s => s.Write(Png), DateTime.Now));
        tab.SetState(TabState.CliExited, 0);
        Assert.True(Directory.Exists(folder)); // the shell still runs: a restarted agent may still want it
        tab.SetState(TabState.Closed, null);
        Assert.False(Directory.Exists(folder));
        // The default folder is the tab's own in its session.
        using var model = TerminalViewModel.For(tab);
        Assert.Equal(ImagePaste.Path, model.ImageMethod);
    }

    /// <summary>The keys and the right click, with the real (headless) clipboard: text wins, an image alone sends claude's Ctrl+V.</summary>
    [Fact]
    public void CtrlVRightClickAndShiftInsertPasteAnImageOrText()
    {
        var session = FakeMirror();
        var typed = UiSession.Run(() =>
        {
            TerminalHider.Supported = true;
            TerminalFocus.Supported = true;
            var vm = new MainViewModel(new AppConfig { ShowWsl = false, Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Enabled = true, Llm = "claude" }] });
            vm.TerminalHider.Find = _ => 0;
            var atlas = vm.Tabs[0];
            atlas.Session = session;
            atlas.Track = session.Track("tab1") ?? new TabTrack("/s/tab-lib.sh", "/s", "tab1");
            atlas.SetState(TabState.Running, null);
            var window = new MainWindow(vm);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                window.OpenTerminalView(atlas);
                for (var i = 0; i < 5; i++) { window.TerminalModel!.Poll(); Dispatcher.UIThread.RunJobs(); }
                Typed(session);
                var canvas = window.TerminalViewControl.TerminalCanvas;
                canvas.Focus();
                var clipboard = window.Clipboard!;
                using var bitmap = new WriteableBitmap(new Avalonia.PixelSize(4, 3), new Avalonia.Vector(96, 96), Avalonia.Platform.PixelFormat.Bgra8888, Avalonia.Platform.AlphaFormat.Premul);
                var results = new List<string>();
                void Settle()
                {
                    for (var i = 0; i < 20; i++) { Dispatcher.UIThread.RunJobs(); Thread.Sleep(5); }
                    results.Add(Typed(session));
                }
                clipboard.SetBitmapAsync(bitmap).GetAwaiter().GetResult();
                window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, null);
                Settle();
                window.KeyPress(Key.V, RawInputModifiers.Control | RawInputModifiers.Shift, PhysicalKey.V, null);
                Settle();
                window.KeyPress(Key.Insert, RawInputModifiers.Shift, PhysicalKey.Insert, null);
                Settle();
                var center = canvas.TranslatePoint(new Avalonia.Point(canvas.Bounds.Width / 2, canvas.Bounds.Height / 2), window)!.Value;
                window.MouseDown(center, MouseButton.Right);
                window.MouseUp(center, MouseButton.Right);
                Settle();
                // Text and an image: the text.
                var both = new DataTransfer();
                var item = new DataTransferItem();
                item.SetText("hello");
                item.SetBitmap(bitmap);
                both.Add(item);
                clipboard.SetDataAsync(both).GetAwaiter().GetResult();
                window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, null);
                Settle();
                // An empty clipboard: nothing.
                clipboard.ClearAsync().GetAwaiter().GetResult();
                window.KeyPress(Key.V, RawInputModifiers.Control, PhysicalKey.V, null);
                Settle();
                return results;
            }
            finally { window.Close(); }
        });
        Assert.Equal(["\u0016", "\u0016", "\u0016", "\u0016", TerminalKeys.PasteStart + "hello" + TerminalKeys.PasteEnd, ""], typed);
    }
}
