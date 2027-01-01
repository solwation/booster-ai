using System.Diagnostics;
using System.Text;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The mirror channel (#366): bs_pty copies the CLI's output to tabN.screen and takes keys, a size and redraws from tabN.term. The
/// log flag, the header, reading with a cut-back file and a restarted stream, the control file's queue, and a real bs_pty on a
/// pseudo-terminal under script (output, a key round trip, a held and released size, a redraw, and a hangup without leftovers).
/// </summary>
public sealed class TabMirrorTests(Xunit.Abstractions.ITestOutputHelper output) : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-mirror").FullName;

    public void Dispose()
    {
        TestShell.StopLeftovers(_root);
        Directory.Delete(_root, recursive: true);
    }

    [Fact]
    public void AStalledWriterOnlyQueuesKeysForItsOwnTab()
    {
        using var busy = new TabMirror(_root, "tab1");
        using var same = new TabMirror(Path.Combine(_root, "."), "tab1");
        using var other = new TabMirror(_root, "tab2");
        Assert.True(busy.ReserveWrite());
        try
        {
            Assert.True(same.SendText("a"));
            Assert.True(same.Pending);
            Assert.True(other.SendText("b"));
            Assert.Equal("keys Yg==", File.ReadAllText(other.ControlPath).Trim());
            Assert.False(File.Exists(busy.ControlPath));
        }
        finally { busy.ReleaseWrite(); }
        Assert.True(SpinWait.SpinUntil(() => !same.Pending, 3000));
        Assert.Equal("keys YQ==", File.ReadAllText(busy.ControlPath).Trim());
    }

    [Fact]
    public void OnlyACliThatLoggedMirrorReadyProtocolOneHasAMirror()
    {
        Assert.Equal(0, TabLog.Parse("100 cli-start\n200 input-ready protocol=2\n").MirrorProtocol);
        Assert.Equal(1, TabLog.Parse("100 cli-start\n200 mirror-ready protocol=1\n210 input-ready protocol=2\n").MirrorProtocol);
        Assert.Equal(0, TabLog.Parse("100 cli-start\n200 mirror-ready\n").MirrorProtocol);
        // A write error, the CLI's exit, the tab's exit and the next CLI's start each end it.
        Assert.Equal(0, TabLog.Parse("100 cli-start\n200 mirror-ready protocol=1\n300 mirror-off reason=write\n").MirrorProtocol);
        Assert.Equal(0, TabLog.Parse("100 cli-start\n200 mirror-ready protocol=1\n300 cli-exit rc=0\n").MirrorProtocol);
        Assert.Equal(0, TabLog.Parse("100 cli-start\n200 mirror-ready protocol=1\n300 exit\n").MirrorProtocol);
        Assert.Equal(0, TabLog.Parse("100 cli-start\n200 mirror-ready protocol=1\n300 cli-start\n").MirrorProtocol);

        var session = TabSession.Open(Path.Combine(_root, "session"));
        var log = Path.Combine(session.Directory, "tab1.log");
        Assert.Null(session.Mirror("tab1"));
        // An older tab-lib.sh (bs_pty without the mirror), a tab without bs_pty, and a protocol this BoosterAI does not speak.
        foreach (var text in new[] { "1 start pid=1 starttime=1\n100 cli-start\n200 input-ready protocol=2\n", "1 start pid=1 starttime=1\n100 cli-start\n",
            "1 start pid=1 starttime=1\n100 cli-start\n200 mirror-ready protocol=2\n", "1 start pid=1 starttime=1\n100 cli-start\n200 mirror-ready protocol=1\n300 cli-exit rc=0\n" })
        {
            File.WriteAllText(log, text);
            Assert.Null(session.Mirror("tab1"));
        }
        File.WriteAllText(log, "1 start pid=1 starttime=1\n100 cli-start\n200 mirror-ready protocol=1\n");
        Assert.Equal("tab1", session.Mirror("tab1")!.Id);
        // No screen file yet: reads say nothing, without an error.
        Assert.Null(session.Mirror("tab1")!.Read(null));
        Assert.Null(session.Mirror("tab1")!.ReadHeader());
    }

    [Fact]
    public void AnIdleReadOfAnUnchangedFileSkipsTheHeaderAndAllocatesLittle()
    {
        var session = TabSession.Open(Path.Combine(_root, "session"));
        File.WriteAllText(Path.Combine(session.Directory, "tab1.log"), "1 start pid=1 starttime=1\n100 cli-start\n200 mirror-ready protocol=1\n");
        var screen = Path.Combine(session.Directory, TabMirror.ScreenFile("tab1"));
        File.WriteAllText(screen, new MirrorHeader("s1", 0, 80, 24, false, null, 0).Format() + "hello");
        File.SetLastWriteTimeUtc(screen, DateTime.UtcNow.AddMinutes(-5)); // quiet for a while, as an idle tab's file is
        using var mirror = session.Mirror("tab1")!;
        var first = mirror.Read(null)!;
        Assert.Equal("hello", Encoding.ASCII.GetString(first.Data));
        var idle = mirror.Read(first.Next)!; // empty: remembers the file's state
        Assert.Empty(idle.Data);
        for (var i = 0; i < 20; i++) mirror.Read(idle.Next); // warm up
        var before = GC.GetAllocatedBytesForCurrentThread();
        var again = mirror.Read(idle.Next)!;
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Empty(again.Data);
        Assert.Equal(idle.Next, again.Next);
        Assert.Equal(idle.Header, again.Header);
        Assert.True(allocated < 500, $"an idle read allocated {allocated} bytes");

        // A terminal view supplies its own buffer. Rechecking an unchanged screen
        // should not create a fresh FileInfo for every pane on every frame (#807).
        var piece = new byte[1024];
        for (var i = 0; i < 20; i++) mirror.Read(idle.Next, piece);
        before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 100; i++) mirror.Read(idle.Next, piece);
        allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 4096, $"100 idle polls allocated {allocated} bytes");

        // New output (a longer file) is read as before.
        File.AppendAllText(screen, " more");
        var more = mirror.Read(again.Next)!;
        Assert.Equal(" more", Encoding.ASCII.GetString(more.Data));
    }

    [Fact]
    public void AViewReadsPieceByPieceIntoOneBufferAndParsesTheHeaderOnce()
    {
        var session = TabSession.Open(Path.Combine(_root, "session"));
        File.WriteAllText(Path.Combine(session.Directory, "tab1.log"), "1 start pid=1 starttime=1\n100 cli-start\n200 mirror-ready protocol=1\n");
        var screen = Path.Combine(session.Directory, TabMirror.ScreenFile("tab1"));
        var output = new byte[1 << 20];
        new Random(502).NextBytes(output);
        File.WriteAllBytes(screen, [.. Encoding.ASCII.GetBytes(new MirrorHeader("s1", 0, 80, 24, false, null, 0).Format()), .. output]);
        using var mirror = session.Mirror("tab1")!;
        var buffer = new byte[32 * 1024];
        var played = new MemoryStream(output.Length);
        MirrorPosition? at = new MirrorPosition("s1", 0);
        Assert.Equal(100, mirror.Read(at, buffer, 100)!.Value.Count); // warm up; a read may also take less than the buffer holds
        var before = GC.GetAllocatedBytesForCurrentThread();
        while (true)
        {
            var read = mirror.Read(at, buffer)!.Value;
            Assert.False(read.Gap);
            Assert.Equal(new MirrorHeader("s1", 0, 80, 24, false, null, 0), read.Header);
            if (read.Count == 0) break;
            played.Write(buffer, 0, read.Count);
            at = read.Next;
        }
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(new MirrorPosition("s1", output.Length), at);
        Assert.True(played.ToArray().AsSpan().SequenceEqual(output));
        // 33 reads of the megabyte: one shared file handle, no megabyte of arrays and no header parsed again (1 MiB and more before, #502).
        Assert.True(allocated < 64 * 1024, $"{allocated / 1024} KiB allocated");

        // A header rewritten in place (a new size) is read as it is now, and a read into an array of its own still fits its bytes.
        using (var file = new FileStream(screen, FileMode.Open, FileAccess.Write, FileShare.ReadWrite))
            file.Write(Encoding.ASCII.GetBytes(new MirrorHeader("s1", 0, 132, 43, true, null, 0).Format()));
        Assert.Equal((132, 43, true), (mirror.ReadHeader()!.Cols, mirror.ReadHeader()!.Rows, mirror.ReadHeader()!.Held));
        var tail = mirror.Read(new MirrorPosition("s1", output.Length - 5))!;
        Assert.Equal(output[^5..], tail.Data);
        Assert.Equal(132, tail.Header.Cols);
    }

    [Fact]
    public void TheHeaderIsOneFixedLengthLine()
    {
        var header = new MirrorHeader("a1b2c3d4", 1048576, 120, 40, true, "0f0f0f0f", 1048700);
        var line = header.Format();
        Assert.Equal(MirrorHeader.Length, line.Length);
        Assert.StartsWith("bs-screen 1 stream=a1b2c3d4 base=1048576 cols=120 rows=40 held=1 redraw=0f0f0f0f at=1048700 ", line);
        Assert.Equal(header, MirrorHeader.Parse(Encoding.ASCII.GetBytes(line)));
        var none = MirrorHeader.Parse(Encoding.ASCII.GetBytes(new MirrorHeader("ff", 0, 80, 24, false, null, 0).Format()))!;
        Assert.Null(none.RedrawToken);
        Assert.False(none.Held);
        // Another version, a cut line or a missing field is no header.
        Assert.Null(MirrorHeader.Parse(Encoding.ASCII.GetBytes(line.Replace("bs-screen 1", "bs-screen 2"))));
        Assert.Null(MirrorHeader.Parse(Encoding.ASCII.GetBytes(line)[..100]));
        Assert.Null(MirrorHeader.Parse(Encoding.ASCII.GetBytes(line.Replace("cols=120", "cols=abc"))));
    }

    [Fact]
    public void HeaderParserKeepsTheLastFieldAndToleratesExtensions()
    {
        static MirrorHeader? Parse(string fields) =>
            MirrorHeader.Parse(Encoding.ASCII.GetBytes(("  bs-screen  1  " + fields).PadRight(MirrorHeader.Length - 1) + "\n"));

        const string required = "rows=30 stream=abc  cols=100 base=0";
        Assert.Equal(new MirrorHeader("abc", 0, 120, 30, true, "aa", 0),
            Parse(required + " extension=a=b ignored held=1 cols=120 redraw=aa at=bad"));
        Assert.Null(Parse(required + " stream="));
        Assert.Null(Parse(required + " rows=2147483648"));
        Assert.Null(Parse(required + " base=-1"));
    }

    private static void Screen(string path, MirrorHeader header, string data) =>
        File.WriteAllBytes(path, Encoding.ASCII.GetBytes(header.Format() + data));

    [Fact]
    public void GrowingScreenReusesOneHandleUntilTheReaderIsReleased()
    {
        using var mirror = new TabMirror(_root, "tab1");
        var path = Path.Combine(_root, TabMirror.ScreenFile("tab1"));
        Screen(path, new MirrorHeader("s1", 0, 80, 24, false, null, 0), "");
        var at = new MirrorPosition("s1", 0);
        var buffer = new byte[8];
        for (var i = 0; i < 30; i++)
        {
            File.AppendAllText(path, "x");
            var read = mirror.Read(at, buffer)!.Value;
            Assert.Equal(1, read.Count);
            at = read.Next;
        }
        Assert.Equal(1, mirror.ScreenOpens);
        mirror.Dispose();
        Assert.Null(mirror.Read(at));
        using var exclusive = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public void AReplacedScreenWithTheSameSizeAndTimestampIsNotTheCachedFile()
    {
        using var mirror = new TabMirror(_root, "tab1");
        var path = Path.Combine(_root, TabMirror.ScreenFile("tab1"));
        var header = new MirrorHeader("s1", 0, 80, 24, false, null, 0);
        var written = DateTime.UtcNow.AddMinutes(-5);
        Screen(path, header, "old");
        File.SetLastWriteTimeUtc(path, written);
        var first = mirror.Read(null)!;
        Assert.Empty(mirror.Read(first.Next)!.Data);
        Screen(path + ".tmp", header with { Stream = "s2" }, "new");
        File.SetLastWriteTimeUtc(path + ".tmp", written);
        // Win32 can rename an open file shared for delete but may reject overwriting it in place.
        if (OperatingSystem.IsWindows()) File.Move(path, path + ".old");
        File.Move(path + ".tmp", path, overwrite: true);
        var next = mirror.Read(first.Next)!;
        Assert.True(next.Gap);
        Assert.Equal("new", Encoding.ASCII.GetString(next.Data));
        Assert.Equal(2, mirror.ScreenOpens);
        File.Delete(path);
        Assert.Null(mirror.Read(next.Next));
        Screen(path, header, "back");
        Assert.Equal("back", Encoding.ASCII.GetString(mirror.Read(next.Next)!.Data));
    }

    [Fact]
    public void AReaderFollowsTheOutputAndSeesWhereItWasCutBack()
    {
        using var mirror = new TabMirror(_root, "tab1");
        var path = Path.Combine(_root, TabMirror.ScreenFile("tab1"));
        var h = new MirrorHeader("s1", 0, 80, 24, false, null, 0);
        Screen(path, h, "hello");
        var first = mirror.Read(null)!;
        Assert.Equal("hello", Encoding.ASCII.GetString(first.Data));
        Assert.Equal(new MirrorPosition("s1", 5), first.Next);
        Assert.False(first.Gap);
        Assert.Equal(new MirrorPosition("s1", 5), mirror.End());
        Screen(path, h, "hello world");
        var second = mirror.Read(first.Next, max: 3)!;
        Assert.Equal(" wo", Encoding.ASCII.GetString(second.Data));
        Assert.Equal("rld", Encoding.ASCII.GetString(mirror.Read(second.Next)!.Data));
        Assert.Empty(mirror.Read(new MirrorPosition("s1", 11))!.Data);
        // Cut back at 11: a reader that had everything goes on without a gap, one that was behind gets a gap.
        Screen(path, h with { Base = 11, Cols = 100 }, "abc");
        var caught = mirror.Read(new MirrorPosition("s1", 11))!;
        Assert.Equal("abc", Encoding.ASCII.GetString(caught.Data));
        Assert.False(caught.Gap);
        Assert.Equal(100, caught.Header.Cols);
        var behind = mirror.Read(new MirrorPosition("s1", 8))!;
        Assert.True(behind.Gap);
        Assert.Equal("abc", Encoding.ASCII.GetString(behind.Data));
        Assert.Equal(new MirrorPosition("s1", 14), behind.Next);
        // A new stream (the CLI restarted in place): from its start, with a gap.
        Screen(path, h with { Stream = "s2" }, "new");
        var restarted = mirror.Read(new MirrorPosition("s1", 14))!;
        Assert.True(restarted.Gap);
        Assert.Equal(new MirrorPosition("s2", 3), restarted.Next);
        // A redraw: its token and where its drawing starts, only for that token.
        Screen(path, h with { Stream = "s2", RedrawToken = "abcd", RedrawAt = 2 }, "new");
        Assert.Equal(new MirrorPosition("s2", 2), mirror.RedrawStart("abcd"));
        Assert.Null(mirror.RedrawStart("ffff"));
        // A file being cut back this moment (only part of the header) reads as nothing yet.
        File.WriteAllText(path, "bs-screen 1 str");
        Assert.Null(mirror.Read(new MirrorPosition("s2", 3)));
    }

    [Fact]
    public void ControlLinesWaitUntilBsPtyTookTheFileAndKeepTheirOrder()
    {
        using var mirror = new TabMirror(_root, "tab1");
        var control = Path.Combine(_root, TabMirror.ControlFile("tab1"));
        Assert.True(mirror.Flush());
        Assert.True(mirror.SendText("a"));
        Assert.Equal("keys " + Convert.ToBase64String("a"u8.ToArray()) + "\n", File.ReadAllText(control));
        Assert.False(mirror.Pending);
        // bs_pty has not taken it: keys join, a newer size replaces one not written yet, a redraw keeps its place.
        Assert.True(mirror.SendText("b" + TerminalKeys.Enter));
        Assert.True(mirror.SendKeys([3]));
        mirror.SetSize(90, 20);
        mirror.SetSize(100, 30);
        var token = mirror.RequestRedraw();
        Assert.Matches("^[0-9a-f]{8}$", token);
        mirror.ReleaseSize();
        Assert.True(mirror.Paste("x\r\ny" + TerminalKeys.PasteEnd, bracketed: true));
        Assert.True(mirror.Pending);
        Assert.False(mirror.Flush());
        File.Delete(control);
        Assert.True(mirror.Flush());
        Assert.False(mirror.Pending);
        Assert.Equal("keys " + Convert.ToBase64String(Encoding.ASCII.GetBytes("b\r\u0003")) + "\nsize 100 30\nredraw " + token + "\nsize release\n"
            + "keys " + Convert.ToBase64String(Encoding.ASCII.GetBytes("\u001b[200~x\ry\u001b[201~")) + "\n", File.ReadAllText(control));
        Assert.Throws<ArgumentOutOfRangeException>(() => mirror.SetSize(0, 30));
        Assert.Equal("\u001bOA", TerminalKeys.Arrow('A', application: true));
        Assert.Equal("\u001b[D", TerminalKeys.Arrow('D'));
        Assert.Equal("\u0003", TerminalKeys.Ctrl('c'));
        // A tab that stopped taking it: what waits stays bounded.
        Assert.False(mirror.SendKeys(new byte[TabMirror.MaxPending + 1]));
    }

    [Fact]
    public void StreamBoundWritesDropPendingKeysAfterARestart()
    {
        using var mirror = new TabMirror(_root, "tab1");
        var path = Path.Combine(_root, TabMirror.ScreenFile("tab1"));
        var control = Path.Combine(_root, TabMirror.ControlFile("tab1"));
        var header = new MirrorHeader("s1", 0, 80, 24, false, null, 0);
        Screen(path, header, "");
        Assert.True(mirror.BindInputToCurrentStream());
        Assert.True(mirror.SendText("/compact"));
        Assert.True(mirror.SendText(TerminalKeys.Enter));
        Assert.True(mirror.Pending);

        Screen(path, header with { Stream = "s2" }, "");
        File.Delete(control);
        Assert.True(mirror.Flush());
        Assert.False(mirror.Pending);
        Assert.False(File.Exists(control));
    }

    /// <summary>
    /// #385: two mirrors of one tab (a view's old and new one) write while a reader takes the files as bs_pty does. File.Move without
    /// overwrite is not atomic on Linux (it checks, then renames over), so without a shared lock one file could replace the other's;
    /// every key arrives exactly once, and each mirror's keys in their order.
    /// </summary>
    [Fact]
    public void TwoMirrorsOfOneTabNeverReplaceEachOthersKeys()
    {
        var control = Path.Combine(_root, TabMirror.ControlFile("tab1"));
        using var a = new TabMirror(_root, "tab1");
        using var b = new TabMirror(_root, "tab1");
        var taken = new StringBuilder();
        var done = false;
        var reader = new Thread(() =>
        {
            while (!Volatile.Read(ref done) || File.Exists(control) || a.Pending || b.Pending)
            {
                try
                {
                    var text = ControlFileTaker.Take(control);
                    foreach (var line in (text ?? []).Where(l => l.Length > 0))
                        taken.Append(Encoding.ASCII.GetString(Convert.FromBase64String(line[5..])));
                }
                // Gone (FileNotFoundException), or on Windows still open by the mirror that writes it (a sharing violation): read it
                // again next round. The keys are only taken after the delete succeeded, so a retry never counts them twice.
                catch (IOException) { }
                Thread.Sleep(1);
            }
        });
        reader.Start();
        void Type(TabMirror mirror, char tag)
        {
            for (var i = 0; i < 300; i++)
            {
                Assert.True(mirror.SendText($"{tag}{i:D3};"));
                if (i % 7 == 0) Thread.Sleep(1);
            }
        }
        var other = new Thread(() => Type(b, 'b'));
        other.Start();
        Type(a, 'a');
        other.Join();
        Assert.True(SpinWait.SpinUntil(() => !a.Pending && !b.Pending, 10000));
        Volatile.Write(ref done, true);
        Assert.True(reader.Join(10000));
        var keys = taken.ToString().Split(';', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(Enumerable.Range(0, 300).Select(i => $"a{i:D3}"), keys.Where(k => k[0] == 'a'));
        Assert.Equal(Enumerable.Range(0, 300).Select(i => $"b{i:D3}"), keys.Where(k => k[0] == 'b'));
    }

    private const string Stub = """
import os, signal, tty, time, fcntl, termios, struct
def winch(*_):
    r, c = struct.unpack("HHHH", fcntl.ioctl(0, termios.TIOCGWINSZ, b"\0" * 8))[:2]
    os.write(1, b"size %d %d\r\n" % (c, r))
signal.signal(signal.SIGWINCH, winch)
tty.setraw(0)
# Modes as Claude Code sets them (once, at its start), one sequence cut in two.
os.write(1, b"\x1b[?2004h\x1b[?1000;1006h\x1b[?1006l\x1b[>1u\x1b[<u\x1b[>")
time.sleep(0.2)
os.write(1, b"5ustub-ready\r\n")
while True:
    b = os.read(0, 1024)
    if not b:
        break
    if b == b"!":
        for i in range(12000):
            os.write(1, b"%05d " % i + b"x" * 94 + b"\r\n")
        os.write(1, b"big-done\r\n")
        continue
    with open(os.environ["STUB_GOT"], "a") as f:
        f.write("%f %s\n" % (time.monotonic(), b.hex()))
    os.write(1, b"got:" + b.hex().encode() + b"\r\n")
""";

    /// <summary>
    /// A real bs_pty in both modes (claude: input requests, codex: focus only) under a terminal from script, with a stub CLI that
    /// echoes its keys in hex and prints its size on every SIGWINCH. The mirror holds the CLI's output; keys sent through it arrive
    /// byte for byte within the latency budget; a held size reaches the CLI and keeps the tab's own resize from it until released;
    /// a redraw bumps the width and the header says where the drawing starts; a hangup of the terminal leaves no process behind.
    /// </summary>
    [LinuxTheory]
    [InlineData("claude")]
    [InlineData("codex")]
    public void ARealTabMirrorsItsOutputAndTakesKeysSizesAndRedraws(string llm)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/script") || !OnPath("python3")) return;
        var session = new TabSession(Path.Combine(_root, "sessions"), DateTime.UtcNow);
        var track = session.NewTrack()!;
        var tab = new TabConfig { Llm = llm, Directory = session.Directory };
        string In(string name) => Path.Combine(session.Directory, name);
        File.WriteAllText(In("stub.py"), Stub);
        var stub = llm + "() { STUB_GOT=" + Launcher.Quote(In("got")) + " python3 " + Launcher.Quote(In("stub.py")) + "\n}\nexport -f " + llm + "\n";
        var body = stub + "tty > " + Launcher.Quote(In("tabtty")) + "\n" + Launcher.TabScript(tab, track: track);
        var psi = new ProcessStartInfo("script") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-qefc");
        psi.ArgumentList.Add("stty rows 30 cols 101 && bash --noprofile --norc -ic '" + body.Replace("'", "'\\''") + "'");
        psi.ArgumentList.Add("/dev/null");
        TestShell.Configure(psi, _root);
        using var process = Process.Start(psi)!;
        _ = process.StandardOutput.ReadToEndAsync();
        _ = process.StandardError.ReadToEndAsync();
        try
        {
            Assert.True(SpinWait.SpinUntil(() => session.Mirror(track.Id) is { } m && Text(m, null).Contains("stub-ready"), 30000));
            using var mirror = session.Mirror(track.Id)!;
            var header = mirror.ReadHeader()!;
            Assert.Equal((101, 30, false), (header.Cols, header.Rows, header.Held));
            var at = mirror.End()!.Value;

            // A view announces itself as it opens ("alive"): bs_pty then looks for keys every 0.02 s instead of every 0.5 s (#385).
            mirror.KeepAlive();
            Assert.True(SpinWait.SpinUntil(() => !File.Exists(In(TabMirror.ControlFile(track.Id))), 5000));
            // #794: check at the PTY itself, after BoosterAI has already decided to notify.
            var peers = In(TabMailbox.PeersFile(track.Id));
            var inbox = Directory.CreateDirectory(In(TabMailbox.InboxDirectory(track.Id))).FullName;
            var contact = Path.Combine(inbox, "123-test.json");
            File.WriteAllText(peers, """{"tabs":[{"address":"@a","running":true}],"outside":[{"address":"@other","available":true,"allowed":false},{"address":"@allowed","available":true,"allowed":true}]}""");
            Thread.Sleep(1100); // bs_pty requires quiet output.
            void Notify(long since, string expected, string address = "@a")
            {
                var token = Guid.NewGuid().ToString("N");
                Assert.True(mirror.TryNotify(mirror.End()!.Value, since, "123-test.json", address, token, "BoosterAI"));
                Assert.True(SpinWait.SpinUntil(() => !File.Exists(In(TabMirror.ControlFile(track.Id))), 5000));
                Assert.Equal(token, session.ReadLog(track.Id)!.NoticeToken);
                Assert.Equal(expected, session.ReadLog(track.Id)!.NoticeResult);
            }
            Notify(1, "read"); // The receiver took the file just before the notification.
            File.WriteAllText(contact, "{}");
            Notify(1, "denied", "@other");
            Notify(1, "submitted", "@allowed");
            var expectedNotice = Convert.ToHexStringLower(Encoding.ASCII.GetBytes("\x1b[200~BoosterAI\x1b[201~\r"));
            Assert.True(SpinWait.SpinUntil(() => Got() == expectedNotice, 5000), Got());
            File.Delete(In("got"));
            // Keys: Enter, Ctrl+C, an arrow and a bracketed paste, written to the CLI at once (no idle wait).
            var keys = "ab" + TerminalKeys.Enter + TerminalKeys.Ctrl('C') + TerminalKeys.Arrow('A');
            var started = Stopwatch.GetTimestamp();
            Assert.True(mirror.SendText(keys));
            Assert.True(mirror.Paste("x\ny", bracketed: true));
            Assert.True(SpinWait.SpinUntil(() => File.Exists(In("got")), 5000));
            var arrived = Stopwatch.GetElapsedTime(started);
            var hex = Convert.ToHexStringLower(Encoding.ASCII.GetBytes(keys + "\u001b[200~x\ry\u001b[201~"));
            Assert.True(SpinWait.SpinUntil(() => Got().Contains(hex), 5000), Got());
            Assert.True(SpinWait.SpinUntil(() => Text(mirror, at).Replace("\r\n", "").Replace("got:", "").Contains(hex), 5000));
            var echoed = Stopwatch.GetElapsedTime(started);
            output.WriteLine($"{llm}: keys reached the CLI after {arrived.TotalMilliseconds:F0} ms, its echo was in the mirror after {echoed.TotalMilliseconds:F0} ms");
            Assert.True(arrived < TimeSpan.FromMilliseconds(500), $"keys took {arrived.TotalMilliseconds} ms");
            // Fast typing (#385): 300 keys sent one by one as quickly as a key repeat or a typist can, a paste among them; every
            // byte reaches the CLI once and in order, though most wait in memory while bs_pty has not taken the previous file yet.
            var gotBefore = Got().Length;
            var typing = new StringBuilder();
            for (var i = 0; i < 300; i++)
            {
                var k = ((char)('a' + i % 26)).ToString();
                typing.Append(k);
                Assert.True(mirror.SendText(k));
                if (i == 150)
                {
                    Assert.True(mirror.Paste("pasted\ntext", bracketed: false));
                    typing.Append("pasted\rtext");
                }
                Thread.Sleep(2);
            }
            var typed = Convert.ToHexStringLower(Encoding.ASCII.GetBytes(typing.ToString()));
            Assert.True(SpinWait.SpinUntil(() => Got().Length >= gotBefore + typed.Length, 10000), Got()[gotBefore..]);
            Assert.Equal(typed, Got()[gotBefore..]);

            // Keys from BoosterAI's view count as typed in the tab (an auto-clear must not type over them).
            Assert.True(SpinWait.SpinUntil(() => session.ReadLog(track.Id) is { InputTypedAt: not null }, 5000));

            Thread.Sleep(1100);
            Notify(1, "unsafe"); // A key since the idle boundary prevents even a stale request from submitting a draft.
            Thread.Sleep(100);
            Assert.Equal(typed, Got()[gotBefore..]);

            // A held size reaches the CLI; the tab's own resize waits until it is released.
            at = mirror.End()!.Value;
            mirror.SetSize(100, 28);
            Assert.True(SpinWait.SpinUntil(() => Text(mirror, at).Contains("size 100 28"), 5000));
            Assert.Equal((100, 28, true), Size(mirror));
            var stty = Process.Start("stty", ["-F", File.ReadAllText(In("tabtty")).Trim(), "rows", "40", "cols", "120"])!;
            Assert.True(stty.WaitForExit(10000));
            Thread.Sleep(500);
            Assert.DoesNotContain("size 120 40", Text(mirror, at));
            Assert.Equal((100, 28, true), Size(mirror));
            mirror.ReleaseSize();
            Assert.True(SpinWait.SpinUntil(() => Text(mirror, at).Contains("size 120 40"), 5000));
            Assert.Equal((120, 40, false), Size(mirror));

            // 1.2 MB of output: the file is cut back to the header and stays under the limit; a reader that was behind sees the gap.
            var before = mirror.End()!.Value;
            Assert.True(mirror.SendText("!"));
            Assert.True(SpinWait.SpinUntil(() => Text(mirror, before).Contains("big-done"), 15000));
            var cut = mirror.Read(before)!;
            Assert.True(cut.Gap);
            Assert.True(cut.Header.Base > before.Offset);
            Assert.InRange(new FileInfo(In(TabMirror.ScreenFile(track.Id))).Length, 1, MirrorHeader.Length + TabMirror.Limit);

            // A redraw: one column narrower for a moment, then back; the header says where that drawing starts.
            var token = mirror.RequestRedraw();
            Assert.True(SpinWait.SpinUntil(() => mirror.RedrawStart(token) is not null, 5000));
            var redraw = mirror.RedrawStart(token);
            Assert.True(SpinWait.SpinUntil(() => Text(mirror, redraw).Contains("size 119 40\r\nsize 120 40"), 5000), Text(mirror, redraw));
            Assert.Equal((120, 40, false), Size(mirror));
            // The modes the CLI set before the cut come first (#528): a view that opens late still knows them.
            Assert.StartsWith("\u001b[?1000h\u001b[?2004h\u001b[=5;1usize 119 40", Text(mirror, redraw));
            var late = new TerminalEmulator();
            late.Feed(Text(mirror, redraw));
            Assert.True(late.ExtendedKeys && late.BracketedPaste && late.MouseMode == 1000 && !late.SgrMouse);

            // The tab is closed: its shell gets HUP and the terminal goes away (script, which ignores HUP, stands in for it), so the
            // pseudo-terminal hangs up. Everything under it ends: the shell, script, bs_pty and the CLI.
            var shell = session.ReadLog(track.Id)!.Pid!.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            Assert.True(Process.Start("kill", ["-HUP", shell])!.WaitForExit(5000));
            process.Kill();
            Assert.True(process.WaitForExit(15000));
            Assert.True(SpinWait.SpinUntil(() => Leftovers(_root).Count == 0, 15000), string.Join(", ", Leftovers(_root)));
            Assert.False(File.Exists(In(TabMirror.ControlFile(track.Id))));
            // The tab's exit deletes its copy of the screen.
            Assert.False(File.Exists(In(TabMirror.ScreenFile(track.Id))));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
        }

        string Got() => File.Exists(In("got")) ? string.Concat(File.ReadAllLines(In("got")).Select(l => l.Split(' ')[1])) : "";
    }

    private static string Text(TabMirror mirror, MirrorPosition? from)
    {
        var text = new StringBuilder();
        while (mirror.Read(from) is { Data.Length: > 0 } chunk)
        {
            text.Append(Encoding.UTF8.GetString(chunk.Data));
            from = chunk.Next;
        }
        return text.ToString();
    }

    private static (int, int, bool) Size(TabMirror mirror) => mirror.ReadHeader() is { } h ? (h.Cols, h.Rows, h.Held) : default;

    /// <summary>Processes whose working directory is under <paramref name="root"/> (the tab's shell, script, bs_pty and the stub CLI).</summary>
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
