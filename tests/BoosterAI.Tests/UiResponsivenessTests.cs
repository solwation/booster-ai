using System.Diagnostics;
using Avalonia.Threading;
using BoosterAI;
using BoosterAI.Tests;
using Xunit;

/// <summary>#612: the UI-thread watchdog and the paths that no longer read files or WSL on the UI thread on every tick.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class UiResponsivenessTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-ui-responsiveness-").FullName;

    public UiResponsivenessTests() => ConfigStore.UseFile(Path.Combine(_root, "config.json"));

    public void Dispose() => TestFolder.Delete(_root);

    private string LogFile => Path.Combine(_root, UiWatchdog.FileName);

    /// <summary>A stand-in UI thread: runs each ping after <paramref name="busy"/> (blocked); <see cref="_activity"/> is what it does meanwhile.</summary>
    private static Action<Action> SlowThread(Func<TimeSpan> busy) => work => new Thread(() =>
    {
        Thread.Sleep(busy());
        work();
    }) { IsBackground = true }.Start();

    private static void WaitFor(Func<bool> done)
    {
        var limit = Stopwatch.StartNew();
        while (!done() && limit.Elapsed < TimeSpan.FromSeconds(10)) Thread.Sleep(10);
    }

    [Fact]
    public void ASlowAnswerWritesOneLineWithTheDelayAndTheActivity()
    {
        var slow = true;
        using var watchdog = new UiWatchdog(SlowThread(() => slow ? TimeSpan.FromMilliseconds(400) : TimeSpan.Zero), LogFile,
            interval: TimeSpan.FromMilliseconds(20), version: "9.9.9", activity: () => "status-poll-apply");
        watchdog.Start();
        WaitFor(() => watchdog.Written >= 1);
        slow = false;
        Thread.Sleep(200);
        watchdog.Dispose();

        var lines = File.ReadAllLines(LogFile);
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z run version=9\.9\.9 os=\w+ threshold-ms=250$", lines[0]);
        var line = lines[1];
        Assert.Matches(@"^\d{4}-\d\d-\d\dT\d\d:\d\d:\d\d\.\d{3}Z ui-delay-ms=\d+ activity=status-poll-apply$", line);
        var delay = int.Parse(System.Text.RegularExpressions.Regex.Match(line, @"ui-delay-ms=(\d+)").Groups[1].Value);
        Assert.InRange(delay, 250, 5000);
        // Fast answers after it add nothing, and no path, user or machine name is written.
        Assert.All(lines.Skip(1), l => Assert.Contains("activity=status-poll-apply", l));
        Assert.DoesNotContain(Environment.UserName, File.ReadAllText(LogFile), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(_root, File.ReadAllText(LogFile));
    }

    [Fact]
    public void FastAnswersWriteNothing()
    {
        // A busy thread pool can turn a queued reply into a real stall. Answer inline and
        // wait for the next ping so the watchdog has finished processing the first reply.
        using var secondReply = new ManualResetEventSlim();
        var replies = 0;
        using (var watchdog = new UiWatchdog(reply =>
        {
            reply();
            if (++replies == 2) secondReply.Set();
        }, LogFile, interval: TimeSpan.FromMilliseconds(5)))
        {
            watchdog.Start();
            Assert.True(secondReply.Wait(TimeSpan.FromSeconds(10)));
        }
        Assert.False(File.Exists(LogFile));
    }

    [Fact]
    public void AHangIsWrittenWhileItLastsSoAClosedAppKeepsIt()
    {
        using var release = new ManualResetEventSlim();
        using var watchdog = new UiWatchdog(work => new Thread(() => { release.Wait(); work(); }) { IsBackground = true }.Start(),
            LogFile, interval: TimeSpan.FromMilliseconds(20), ongoingAfter: TimeSpan.FromMilliseconds(500), activity: () => "voice-tick");
        watchdog.Start();
        WaitFor(() => watchdog.Written >= 1);
        // Still blocked: the line is already on disk.
        Assert.Contains(File.ReadAllLines(LogFile), l => l.Contains(" ongoing activity=voice-tick", StringComparison.Ordinal));
        release.Set();
        WaitFor(() => watchdog.Written >= 2);
        watchdog.Dispose();
        Assert.Contains(File.ReadAllLines(LogFile), l => !l.Contains("ongoing") && l.Contains("ui-delay-ms=") && l.EndsWith("activity=voice-tick", StringComparison.Ordinal));
    }

    [Fact]
    public void TheFileIsCappedAndTheOlderPartKeptOnce()
    {
        File.WriteAllText(LogFile, new string('x', (int)UiWatchdog.MaxBytes));
        File.WriteAllText(LogFile + ".1", "older");
        using var watchdog = new UiWatchdog(_ => { }, LogFile);
        watchdog.Append(watchdog.Line(TimeSpan.FromMilliseconds(300), null, ongoing: false));
        Assert.Equal(UiWatchdog.MaxBytes, new FileInfo(LogFile + ".1").Length);
        var lines = File.ReadAllLines(LogFile);
        Assert.Equal(2, lines.Length);
        Assert.EndsWith("ui-delay-ms=300 activity=-", lines[1], StringComparison.Ordinal);
    }

    /// <summary>With live bindings, five 100 ms ticks share a single recipient check (#612, #691).</summary>
    [Fact]
    public Task TheVoiceWindowReadsTheRecipientsFilesTwicePerSecond() => UiSession.RunAsync(async () =>
    {
        using var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Llm = "claude" }] });
        var row = vm.Tabs[0];
        row.LaunchedAs = new() { Llm = "claude" }; row.Session = new TabSession(_root, DateTime.UtcNow); row.Track = row.Session.NewTrack();
        var screen = Path.Combine(row.Session.Directory, row.Track!.Id + ".screen");
        File.WriteAllText(Path.Combine(row.Session.Directory, row.Track.Id + ".log"), "1 start pid=42 starttime=1\n2 cli-start\n3 mirror-ready protocol=1\n4 ready\n");
        File.WriteAllText(screen, new MirrorHeader("first", 0, 80, 24, false, null, 0).Format());
        row.SetState(TabState.Running, null); row.RefreshInputState(row.Session.ReadLog(row.Track.Id), DateTime.UtcNow);
        var real = vm.VoiceRecipientFor(row)!;
        var now = DateTimeOffset.UtcNow;
        var reads = 0;
        var counted = real with { IsValid = () => { reads++; return real.IsValid(); } };
        await using var model = new VoicePromptViewModel(null, null, new("", "Ubuntu", false, true, "claude", "standard", ""), [counted], clock: () => now);
        model.ShowSample(false);
        var window = new VoicePromptWindow(model) { Sample = true };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            Assert.True(model.CanSend);
            reads = 0;
            for (var i = 0; i < 20; i++) { now = now.AddMilliseconds(100); model.Tick(); Dispatcher.UIThread.RunJobs(); }
            Assert.Equal(4, reads);
            // A restarted CLI is noticed on the next refresh.
            File.WriteAllText(screen, new MirrorHeader("replacement", 0, 80, 24, false, null, 0).Format());
            now = now.AddMilliseconds(500); model.Tick(); Dispatcher.UIThread.RunJobs();
            Assert.False(model.CanSend);
            Assert.True(model.HasRecipientWarning);
        }
        finally { window.Close(); }
    });

    /// <summary>
    /// A context command (also the one the poll's application sends when a tab turns idle) and the orchestra reload ran on the UI thread
    /// with <c>TabSession.Liveness</c>, which reads <c>\\wsl.localhost\distro\proc</c> on Windows (#612). After a poll they use its reading.
    /// </summary>
    [LinuxFact(LinuxOnly.FileSystem)]
    public async Task AfterAPollTheUiThreadChecksDoNotReadProcAgain()
    {
        if (!OperatingSystem.IsLinux()) return;
        using var vm = new MainViewModel(new AppConfig { Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Enabled = true }] }) { WatchTabLogs = false };
        var row = vm.Tabs[0];
        var session = new TabSession(Path.Combine(_root, "sessions"), DateTime.UtcNow);
        var pid = Environment.ProcessId;
        var start = TabStatus.ParseProcStartTime(File.ReadAllText($"/proc/{pid}/stat"))!.Value;
        var idle = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds();
        row.Session = session; row.Track = session.NewTrack()!; row.LaunchedAs = row.ToConfig(forLaunch: true); row.LaunchedAt = DateTime.UtcNow.AddMinutes(-5);
        File.WriteAllText(Path.Combine(session.Directory, row.Track.Id + ".log"),
            $"1 start pid={pid} starttime={start}\n2 cli-start\n3 mirror-ready protocol=1\n{idle - 1000} busy\n{idle} idle\n");
        row.SetState(TabState.Running, null);
        var keys = new List<string>();
        vm.ContextKeys = _ => keys.Add;
        vm.ContextDelay = _ => Task.CompletedTask;
        var procReads = 0;
        vm.TabLiveness = distro => { procReads++; return TabSession.Liveness(distro); };

        // Before any poll the check reads /proc itself.
        Assert.True(vm.SendContextCommand(row, ContextCommand.CompactKind, interrupt: false));
        Assert.Equal(1, procReads);

        vm.Poll();
        await vm.PollTask;
        procReads = 0;
        keys.Clear();
        Assert.True(vm.SendContextCommand(row, ContextCommand.CompactKind, interrupt: false));
        Assert.NotEmpty(keys);
        vm.ReloadOrchestra(row);
        Assert.Equal(0, procReads);
    }
}
