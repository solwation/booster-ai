using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

public sealed class MaintenanceProgressTests
{
    private static WslCommandResult Result(string output = "", int exit = 0, bool timeout = false) => new(true, timeout, exit, output, TimeSpan.Zero);

    [Fact]
    public void SplitAnsiCrLfOscAndPartialLinesRemainReadable()
    {
        var output = new MaintenanceOutput();
        output.Append("\uFEFFW\0S\0L\r\n\x1b[3", false);
        output.Append("2mDownloading 1%\x1b[0m\rDown", false);
        output.Append("loading 2%\r", false);
        output.Append("\n\x1b]0;hidden title\x1b", false);
        output.Append("\\partial", false);
        output.Append("failure \x1b[31mreason\x1b[0m", true);
        Assert.Equal("WSL\nDownloading 2%\npartial\n[stderr]\nfailure reason", output.Snapshot());
    }

    [Fact]
    public void HugeStreamsKeepRecentTextAndEarlyAptDiagnosticWithinFixedBounds()
    {
        var output = new MaintenanceOutput();
        output.Append("W: Failed to fetch index\n" + new string('x', 2_000_000) + "\nlast stdout", false);
        output.Append(new string('e', 2_000_000) + "\nlast stderr", true);
        var text = output.Snapshot();
        Assert.StartsWith("W: Failed to fetch index\n", text);
        Assert.Contains(MaintenanceOutput.Truncated, text);
        Assert.Contains("last stdout", text); Assert.EndsWith("last stderr", text);
        Assert.True(text.Length < 2 * MaintenanceOutput.StreamLimit + 1200);
        Assert.False(AptUpdateLogic.Complete(Result(text))); // exit zero cannot erase an early index failure
        output.Append("\nE: actual failure\n" + new string('x', 1_000_000), false);
        output.Append("\nW: later warning\n" + new string('y', 1_000_000), true);
        Assert.StartsWith("E: actual failure\n", output.Snapshot()); // A later warning cannot displace a fatal diagnostic.

    }

    [Fact]
    public void ChunkRateDoesNotBecomeNotificationRateAndObservedAptPhasesAreHonest()
    {
        using var progress = new MaintenanceProgress();
        progress.Start("lists");
        var outputChanges = 0;
        progress.PropertyChanged += (_, e) => { if (e.PropertyName == nameof(progress.Output)) outputChanges++; };
        for (var i = 0; i < 10_000; i++) progress.Append("short chunk\n", false);
        Assert.Equal(0, outputChanges);
        progress.Flush(); Assert.Equal(1, outputChanges);
        progress.SetPhase("upgrade", aptPackages: true);
        progress.Append("Get:1 example sample", false); progress.Flush();
        Assert.Equal(Loc.Get("maintenance.downloading"), progress.Phase);
        progress.Append("\nUnpack", false); progress.Flush();
        Assert.Equal(Loc.Get("maintenance.downloading"), progress.Phase);
        progress.Append("ing sample (2) ...\n", false); progress.Flush();
        Assert.Equal(Loc.Get("maintenance.unpacking"), progress.Phase);
        progress.Append("Setting up sample (2) ...\n", false); progress.Flush();
        Assert.Equal(Loc.Get("maintenance.configuring"), progress.Phase);
        progress.Complete(); Assert.False(progress.IsBusy); Assert.True(progress.IsVisible);
        var saved = progress.Output;
        progress.Dispose(); progress.Append("late", true); progress.Flush();
        Assert.Equal(saved, progress.Output);
    }

    private sealed class Steps : IWslUpdateSteps
    {
        public bool Supported => true;
        public List<string[]> Calls { get; } = [];
        public Func<string[], CancellationToken, Action<string, bool>, Task<WslCommandResult>> Stream = (_, _, _) => Task.FromResult(Result());
        public Task<string> LatestAsync(CancellationToken cancellation) => Task.FromResult("{\"tag_name\":\"2.6.1\",\"draft\":false,\"prerelease\":false}");
        public Task<WslCommandResult> RunAsync(string[] args, TimeSpan timeout, CancellationToken cancellation)
        {
            Calls.Add(args);
            return Task.FromResult(Result(args[0] == "--version" ? "WSL version: 2.5.0.0" : "BOOSTER_APT_STAMP=0\n0 upgraded, 0 newly installed, 0 to remove and 0 not upgraded.\n"));
        }
        public Task<WslCommandResult> RunAsync(string[] args, TimeSpan timeout, CancellationToken cancellation, Action<string, bool> output)
        { Calls.Add(args); return Stream(args, cancellation, output); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AptPublishesBeforeCompletionRetainsFailureAndNeverStartsUpgradeAfterFailedRefresh(bool timeout)
    {
        var steps = new Steps();
        using var vm = new AptUpdateViewModel(new(), () => { }, steps);
        await vm.CheckAsync();
        var entered = new TaskCompletionSource(); var finish = new TaskCompletionSource<WslCommandResult>();
        steps.Stream = (_, _, output) => { output("Reading package lists...\n", false); output("E: network failed\n", true); entered.SetResult(); return finish.Task; };
        var update = vm.UpdateAsync(true);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            vm.Progress.Flush(); Assert.True(vm.IsBusy); Assert.True(vm.Progress.IsBusy);
            Assert.Contains("Reading package lists", vm.Progress.Output); Assert.Contains("[stderr]\nE: network failed", vm.Progress.Output);
            // Showing/hiding the view cannot create another command or release the servicing lock.
            vm.Progress.IsOpen = true; vm.Progress.IsOpen = false;
            await vm.UpdateAsync(true); Assert.Equal(2, steps.Calls.Count);
            finish.SetResult(Result("E: network failed", timeout ? -1 : 100, timeout)); await update;
            Assert.True(vm.Failed); Assert.False(vm.Progress.IsBusy); Assert.Contains("network failed", vm.Progress.Output);
            Assert.Equal(vm.Text, vm.Progress.Phase);
            Assert.Equal(2, steps.Calls.Count);
        }
        finally { finish.TrySetResult(Result(exit: 100)); await update; }
    }

    [Fact]
    public async Task RuntimeStreamsThenVerifiesInstalledVersionAndDisposalIgnoresLateCallbacks()
    {
        var steps = new Steps();
        using var vm = new WslUpdateViewModel(new(), () => { }, steps);
        await vm.CheckAsync();
        var updating = new TaskCompletionSource(); var finish = new TaskCompletionSource<WslCommandResult>();
        Action<string, bool>? callback = null;
        steps.Stream = (args, _, output) =>
        {
            if (args[0] == "--version")
            { Assert.Equal(Loc.Get("maintenance.verifying"), vm.Progress.Phase); return Task.FromResult(Result("WSL version: 2.6.1.0")); }
            callback = output; output("Downloading WSL\rInstalling WSL", false); updating.SetResult(); return finish.Task;
        };
        var update = vm.UpdateAsync(true);
        try
        {
            await updating.Task.WaitAsync(TimeSpan.FromSeconds(5)); vm.Progress.Flush();
            Assert.Equal("Installing WSL", vm.Progress.Output);
            Assert.Equal(Loc.Get("wslUpdate.updating"), vm.Progress.Phase);
            finish.SetResult(Result()); await update;
            Assert.False(vm.Failed); Assert.Equal(vm.Text, vm.Progress.Phase);
            Assert.False(vm.Progress.IsBusy);
            var saved = vm.Progress.Output; var savedPhase = vm.Progress.Phase; vm.Dispose(); callback!("late failure", true); vm.Progress.SetPhase("late phase"); vm.Progress.Flush();
            Assert.Equal(saved, vm.Progress.Output); Assert.Equal(savedPhase, vm.Progress.Phase);
        }
        finally { finish.TrySetResult(Result()); await update; }
    }

    [LinuxFact(LinuxOnly.Behaviour)]
    public async Task RealPipeTransportStreamsBeforeExitAndPreservesBothStreamsOnFailure()
    {
        var marker = Path.Combine(Path.GetTempPath(), "booster-stream-" + Guid.NewGuid().ToString("N"));
        var received = new TaskCompletionSource();
        var info = Prerequisites.Hidden("/bin/sh", ["-c", "printf 'partial'; printf 'diagnostic' >&2; while [ ! -f \"$1\" ]; do sleep 0.02; done; exit 7", "test", marker]);
        var run = WslUpdateSteps.RunProcessAsync(info, TimeSpan.FromSeconds(10), CancellationToken.None,
            (text, error) => { if (!error && text.Contains("partial")) received.TrySetResult(); });
        try
        {
            await received.Task.WaitAsync(TimeSpan.FromSeconds(5)); Assert.False(run.IsCompleted);
            await File.WriteAllTextAsync(marker, "finish");
            var result = await run; Assert.Equal(7, result.ExitCode);
            Assert.Contains("partial", result.Output); Assert.Contains("[stderr]\ndiagnostic", result.Output);
        }
        finally { await File.WriteAllTextAsync(marker, "finish"); await run; File.Delete(marker); }
    }

    [LinuxFact(LinuxOnly.Behaviour)]
    public async Task TimeoutKeepsOutputAndCancellationJoinsTheStartedProcess()
    {
        foreach (var cancel in new[] { false, true })
        {
            int pid = 0;
            var time = new ManualDeadline();
            using var stop = new CancellationTokenSource();
            // The error text is written before the pid line, so once the pid is read it is already in the stderr pipe,
            // whether or not its reader has caught up. The deadline (or cancellation) fires exactly then, not on a wall
            // clock that a loaded machine can outrun before the shell has even started (#480).
            var info = Prerequisites.Hidden("/bin/sh", ["-c", "printf 'useful error' >&2; printf '%s\\n' \"$$\"; exec sleep 30"]);
            var run = WslUpdateSteps.RunProcessAsync(info, TimeSpan.FromMilliseconds(700), stop.Token, (text, error) =>
            {
                if (error || !int.TryParse(text.Trim(), out var parsed)) return;
                pid = parsed;
                if (cancel) stop.Cancel(); else time.Expire();
            }, time);
            if (cancel) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => run);
            else { var result = await run; Assert.True(result.TimedOut); Assert.Contains("useful error", result.Output); }
            Assert.True(pid > 0);
            Assert.Throws<ArgumentException>(() => Process.GetProcessById(pid));
        }
    }

    [LinuxFact(LinuxOnly.Behaviour)]
    public async Task AnEscapedDescendantHoldingThePipesDelaysATimeoutOnlyByTheDrainGrace()
    {
        // The orphaned sleep is outside the killed tree and keeps both pipes open, so the readers never see EOF.
        var time = new ManualDeadline(); var seen = new StringBuilder(); var orphan = 0;
        var info = Prerequisites.Hidden("/bin/sh", ["-c", "(sleep 30 & echo \"orphan $!\"); echo ready; exec sleep 30"]);
        try
        {
            var clock = Stopwatch.StartNew();
            var result = await WslUpdateSteps.RunProcessAsync(info, TimeSpan.FromMinutes(1), CancellationToken.None, (text, error) =>
            {
                if (error) return;
                lock (seen)
                {
                    var all = seen.Append(text).ToString();
                    if (Regex.Match(all, @"orphan (\d+)\n") is { Success: true } match) orphan = int.Parse(match.Groups[1].Value);
                    if (all.Contains("ready\n")) time.Expire();
                }
            }, time);
            Assert.True(result.TimedOut); Assert.Contains("ready", result.Output);
            Assert.True(orphan > 0);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"waited {clock.Elapsed} for a pipe held by an escaped process");
        }
        finally
        {
            if (orphan > 0) try { using var leftover = Process.GetProcessById(orphan); leftover.Kill(); leftover.WaitForExit(); } catch (ArgumentException) { }
        }
    }

    /// <summary>A clock whose timers fire only when the test says so.</summary>
    private sealed class ManualDeadline : TimeProvider
    {
        private readonly List<(TimerCallback Callback, object? State)> _timers = [];
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        { lock (_timers) _timers.Add((callback, state)); return new Timer(); }
        public void Expire()
        {
            (TimerCallback Callback, object? State)[] due;
            lock (_timers) due = [.. _timers];
            foreach (var (callback, state) in due) callback(state);
        }
        private sealed class Timer : ITimer
        {
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }
}
