using System.Text;
using BoosterAI;
using Xunit;

/// <summary>
/// #495: the status poll, the channel read and the terminal view share one parse of a tab log; an unchanged log is not read
/// again, appended lines are parsed on top of the earlier ones, and a shorter or replaced log is read from the start. Every
/// answer equals <see cref="TabLog.Parse"/> of the whole file.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class TabLogCacheTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-logcache-" + Guid.NewGuid().ToString("N"));
    private readonly TabSession _session;
    private const string Id = "tab1";

    public TabLogCacheTests()
    {
        Directory.CreateDirectory(_root);
        _session = new TabSession(_root, DateTime.UtcNow);
    }

    public void Dispose() => TestFolder.Delete(_root);

    private string LogPath => Path.Combine(_session.Directory, Id + ".log");

    private static string B64(string json) => Convert.ToBase64String(Encoding.UTF8.GetBytes(json));

    /// <summary>Every record kind the parser knows, with lines that a later one overrides, base64 payloads and non-ASCII text.</summary>
    private static readonly string Every = string.Join("", new[]
    {
        "1000 start pid=4242 starttime=777",
        "1001 cli-start events=0",
        "1002 interpreter-cli generation=2",
        "1003 update-start", "1004 update-end", "1005 next-start",
        "1006 input-ready protocol=2",
        "1007 mirror-ready protocol=1",
        "1008 ready source=startup",
        "1009 busy",
        "1010 approval msg=" + B64("""{"message":"Claude needs your permission to use Bash — åäö"}"""),
        "1011 input-typed",
        "1012 approval msg=" + B64("""{"message":"second prompt"}"""),
        "1013 resumed",
        "1014 denied cli=agy cmd=" + B64("rm -rf /tmp/x"),
        "1015 waiting",
        "1016 ready",
        "1017 idle",
        "1018 turn-done", "1019 turn-start", "1020 turn-done",
        "1021 input-sent kind=orkester idle=1017",
        "1022 input-skipped kind=clear",
        "1023 focus-in", "1024 focus-out", "1025 focus-in",
        "1026 close-save token=abc", "1027 close-ready", "1028 restart-ready",
        "1029 mirror-off",
        "1030 cli-exit rc=0",
        "garbage line", "", "  \r",
        "1031 cli-start events=12345",
        "1032 denied cli=agy cmd=" + B64("ls ~/ä"),
        "1033 busy",
        "1034 approval msg=" + B64("""{"message":"still waiting"}"""),
        "1035 cli-exit rc=7",
        "1036 exit",
    }.Select(l => l + "\n"));

    private static void AssertSame(TabLog expected, TabLog? actual)
    {
        Assert.NotNull(actual);
        Assert.Equal(expected with { Denied = null }, actual with { Denied = null });
        Assert.Equal(expected.Denied, actual.Denied);
    }

    private void AssertMatchesFullParse()
    {
        var text = File.ReadAllText(LogPath);
        var state = _session.ReadLogState(Id);
        Assert.NotNull(state);
        AssertSame(TabLog.Parse(text), state.Log);
        Assert.Equal(TabLog.LastCliStart(text), state.LastCliStart);
        Assert.Equal(TabLog.LastCliStartEvents(text), state.LastCliStartEvents);
    }

    [Fact]
    public void IncrementalParseEqualsTheFullParseAtEveryCut()
    {
        var bytes = Encoding.UTF8.GetBytes(Every);
        // Cuts at every few bytes: mid line, mid number, mid base64 and mid multi-byte character included.
        File.WriteAllBytes(LogPath, []);
        var written = 0;
        for (var cut = 1; cut <= bytes.Length; cut += cut % 7 + 1)
        {
            using (var f = new FileStream(LogPath, FileMode.Append)) f.Write(bytes, written, cut - written);
            written = cut;
            AssertMatchesFullParse();
        }
        using (var f = new FileStream(LogPath, FileMode.Append)) f.Write(bytes, written, bytes.Length - written);
        AssertMatchesFullParse();
        var log = _session.ReadLog(Id)!;
        Assert.Equal(2, log.CliGeneration);
        Assert.Equal(["ls ~/ä"], log.Denied);
        Assert.True(log.Exited);

        // A byte order mark is dropped as File.ReadAllText drops it.
        File.WriteAllBytes(LogPath, [0xEF, 0xBB, 0xBF, .. bytes]);
        AssertMatchesFullParse();
    }

    [Fact]
    public void AnUnchangedLogIsReadOnceForPollsChannelAndTerminal()
    {
        File.WriteAllText(LogPath, "1000 start pid=1 starttime=2\n1001 cli-start events=0\n1002 busy\n");
        File.WriteAllText(Path.Combine(_session.Directory, TabChannel.EventsFile(Id)), "");
        var first = _session.ReadLog(Id);
        _session.ReadChannel(Id);
        var second = _session.ReadLog(Id);
        _ = _session.ReadMirror(Id);
        Assert.Equal(1, _session.LogReads);
        Assert.Same(first, second);
        Assert.Equal(Activity.Busy, second!.Activity);
    }

    [Fact]
    public void AppendedLinesAreReadFromTheLastOffsetAndAPartialLineAgainWhenComplete()
    {
        File.WriteAllText(LogPath, "1000 start pid=1 starttime=2\n1001 cli-start\n");
        Assert.True(_session.ReadLog(Id)!.CliStarted);
        File.AppendAllText(LogPath, "1002 busy\n1003 cli-ex");
        var partial = _session.ReadLog(Id)!;
        Assert.Equal(Activity.Busy, partial.Activity);
        Assert.Null(partial.CliExit); // "cli-ex" is no event yet
        File.AppendAllText(LogPath, "it rc=4\n");
        Assert.Equal(4, _session.ReadLog(Id)!.CliExit);
        Assert.Equal(3, _session.LogReads);
        AssertMatchesFullParse();
    }

    [Fact]
    public void ATruncatedOrReplacedLogIsReadFromTheStart()
    {
        File.WriteAllText(LogPath, "1000 start pid=1 starttime=2\n1001 cli-start\n1002 busy\n1003 cli-exit rc=1\n");
        Assert.Equal(1, _session.ReadLog(Id)!.CliExit);

        // Shorter: nothing of the old fold survives (no cli-exit, one generation).
        File.WriteAllText(LogPath, "1000 start pid=1 starttime=2\n");
        var truncated = _session.ReadLog(Id)!;
        Assert.Null(truncated.CliExit);
        Assert.False(truncated.CliStarted);
        AssertMatchesFullParse();

        // Replaced by another shell's log that is longer: its first line differs, so it is not read as an append.
        File.WriteAllText(LogPath, "2000 start pid=9 starttime=8\n2001 cli-start\n2002 idle\n");
        var replaced = _session.ReadLog(Id)!;
        Assert.Equal(9, replaced.Pid);
        Assert.Equal(1, replaced.CliGeneration);
        AssertMatchesFullParse();

        // A deleted log is no log, and its parse is dropped.
        File.Delete(LogPath);
        Assert.Null(_session.ReadLog(Id));
        File.WriteAllText(LogPath, "3000 start pid=5 starttime=6\n");
        Assert.Equal(5, _session.ReadLog(Id)!.Pid);
    }

    [Fact]
    public async Task ConcurrentReadersGetTheSameAnswerAsAFullParse()
    {
        File.WriteAllText(LogPath, "1000 start pid=1 starttime=2\n1001 cli-start\n");
        var writer = Task.Run(() =>
        {
            for (var i = 0; i < 300; i++) File.AppendAllText(LogPath, $"{1002 + i} {(i % 2 == 0 ? "busy" : "idle")}\n");
        });
        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            while (!writer.IsCompleted) Assert.NotNull(_session.ReadLog(Id));
        })).ToList();
        await Task.WhenAll(readers.Append(writer));
        AssertMatchesFullParse();
    }

    [LinuxFact(LinuxOnly.FileSystem)]
    public async Task TwoStatusPollsOnAnUnchangedLogReadItOnce()
    {
        if (!OperatingSystem.IsLinux()) return;
        var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas" }] });
        var row = vm.Tabs[0];
        var pid = Environment.ProcessId; // the test process stands in for the tab's live shell
        var start = TabStatus.ParseProcStartTime(File.ReadAllText($"/proc/{pid}/stat"))!.Value;
        row.Session = _session;
        row.Track = _session.NewTrack()!;
        row.LaunchedAs = row.ToConfig(forLaunch: true);
        row.LaunchedAt = DateTime.UtcNow;
        File.WriteAllText(Path.Combine(_session.Directory, row.Track.Id + ".log"), $"1 start pid={pid} starttime={start}\n2 cli-start\n3 busy\n");
        row.SetState(TabState.Running, null);
        vm.Poll();
        await vm.PollTask;
        var afterFirst = _session.LogReads;
        Assert.Equal(1, afterFirst);
        vm.Poll();
        await vm.PollTask;
        Assert.Equal(afterFirst, _session.LogReads);
        Assert.Equal(Activity.Busy, row.Activity);
    }
}
