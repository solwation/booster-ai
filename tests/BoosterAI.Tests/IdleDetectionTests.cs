using System.Text.Json;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// Regression tests for false-busy / stuck "Wait until idle" states (#421):
/// /clear resetting busy/waiting, Esc-interrupted busy falling back after prolonged silence,
/// completed background tasks in Stop hook JSON, shorter output idle timeout for non-hook CLIs,
/// and status-channel Done/Idle/Blocked signals.
/// </summary>
public sealed class IdleDetectionTests
{
    [Fact]
    public void ClearSessionStartResetsBusyAndWaitingToIdleWhileStartupStillYieldsToStartPrompt()
    {
        const string Base = "1000 start pid=1 starttime=2\n1001 cli-start events=0\n";
        // Startup racing a start prompt's busy still stays Busy.
        Assert.Equal(Activity.Busy, TabLog.Parse(Base + "1002 busy\n1003 ready\n").Activity);
        // Explicit /clear resets an interrupted turn (busy) or waiting session to Idle.
        var afterClear = TabLog.Parse(Base + "1002 busy\n1003 ready source=clear\n");
        Assert.Equal(Activity.Idle, afterClear.Activity);
        Assert.False(afterClear.IsWaiting);
        Assert.Null(afterClear.IdleAt);
        // Legacy ready (from an older tabN.claude.json without source=clear) after "waiting" also resets to Idle.
        var legacyClearAfterWaiting = TabLog.Parse(Base + "1002 busy\n1003 waiting\n1004 ready\n");
        Assert.Equal(Activity.Idle, legacyClearAfterWaiting.Activity);
        Assert.False(legacyClearAfterWaiting.IsWaiting);
    }

    [Fact]
    public void InterruptedBusyFallsBackToIdleAfterProlongedOutputSilenceButWaitingAndApprovalStayBusy()
    {
        var root = Path.Combine(Path.GetTempPath(), "bs-idle421-" + Guid.NewGuid().ToString("N"));
        var now = DateTime.UtcNow;
        try
        {
            var session = new TabSession(root, now);
            var track = session.NewTrack()!;
            var timing = Path.Combine(session.Directory, track.Id + ".timing");
            File.WriteAllText(timing, "0.1 7\n");

            var busy = TabLog.Parse("1000 start pid=1 starttime=2\n1001 cli-start\n1002 busy\n");
            // Still busy during short pauses (e.g. waiting for a model response).
            File.SetLastWriteTimeUtc(timing, now.AddSeconds(-TabStatus.OutputIdleTimeout.TotalSeconds - 5));
            Assert.Equal(Activity.Busy, session.ReadActivity(track.Id, busy, now));

            // After prolonged total output silence (Esc interrupt / quota error without Stop hook): falls back to Idle.
            File.SetLastWriteTimeUtc(timing, now.AddSeconds(-TabStatus.BusySilentTimeout.TotalSeconds - 1));
            Assert.Equal(Activity.Idle, session.ReadActivity(track.Id, busy, now));

            // Background-work "waiting" and open permission prompts never time out to Idle.
            var waiting = TabLog.Parse("1000 start pid=1 starttime=2\n1001 cli-start\n1002 busy\n1003 waiting\n");
            Assert.True(waiting.IsWaiting);
            Assert.Equal(Activity.Busy, session.ReadActivity(track.Id, waiting, now));

            var approval = TabLog.Parse("1000 start pid=1 starttime=2\n1001 cli-start\n1002 busy\n1003 approval\n");
            Assert.Equal(Activity.Busy, session.ReadActivity(track.Id, approval, now));
        }
        finally
        {
            TestShell.StopLeftovers(root);
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void ChannelDoneOrIdleRefinesNonHookAndWaitingTabsOnceOutputSettles()
    {
        var now = DateTime.UtcNow;
        var quietOutput = now.AddSeconds(-TabStatus.ChannelIdleSettle.TotalSeconds - 1);
        var freshOutput = now.AddSeconds(-1);
        var nonHookLog = TabLog.Parse("1000 start pid=1 starttime=2\n1001 cli-start\n");
        var doneChannel = new TabChannelState(new AgentStatus(AgentState.Done, "Klart", 5000), [], [], null);
        var workingChannel = new TabChannelState(new AgentStatus(AgentState.Working, "Bygger", 5000), [], [], null);

        // Non-hook CLI (codex/agy) with Done status: Busy while output is still arriving, Idle once settled.
        Assert.Equal(Activity.Busy, TabStatus.ApplyChannelIdle(Activity.Busy, nonHookLog, freshOutput, now, doneChannel));
        Assert.Equal(Activity.Idle, TabStatus.ApplyChannelIdle(Activity.Busy, nonHookLog, quietOutput, now, doneChannel));
        Assert.Equal(Activity.Busy, TabStatus.ApplyChannelIdle(Activity.Busy, nonHookLog, quietOutput, now, workingChannel));

        // Newer user typing after the Done report keeps the tab Busy.
        var typedAfterDone = TabLog.Parse("1000 start pid=1 starttime=2\n1001 cli-start\n9000 input-typed\n");
        Assert.Equal(Activity.Busy, TabStatus.ApplyChannelIdle(Activity.Busy, typedAfterDone, quietOutput, now, doneChannel));

        // Claude "waiting" with explicit Done for the current turn counts as Idle once settled (while old Done from a previous turn does not).
        var waiting = TabLog.Parse("1000 start pid=1 starttime=2\n1001 cli-start\n4000 busy\n6000 waiting\n");
        Assert.Equal(Activity.Idle, TabStatus.ApplyChannelIdle(Activity.Busy, waiting, quietOutput, now, doneChannel));
        var waitingNewerTurn = TabLog.Parse("1000 start pid=1 starttime=2\n1001 cli-start\n7000 busy\n8000 waiting\n");
        Assert.Equal(Activity.Busy, TabStatus.ApplyChannelIdle(Activity.Busy, waitingNewerTurn, quietOutput, now, doneChannel));

        // Active CPU always wins when TabCpu.Combine runs afterwards.
        var refined = TabStatus.ApplyChannelIdle(Activity.Busy, nonHookLog, quietOutput, now, doneChannel);
        Assert.Equal(Activity.Working, TabCpu.Combine(refined, cpuActive: true));
    }

    [LinuxTheory]
    [InlineData("""{"hook_event_name":"Stop","background_tasks":[{"id":"b1","type":"shell","status":"completed"}],"session_crons":[]}""", "idle")]
    [InlineData("""{"hook_event_name":"Stop","background_tasks":[{"id":"b1","type":"shell","status":"failed"},{"id":"b2","type":"shell","status":"stopped"}],"session_crons":[]}""", "idle")]
    [InlineData("""{"hook_event_name":"Stop","background_tasks":[{"id":"b1","type":"shell","status":"completed"},{"id":"b2","type":"shell","status":"running"}],"session_crons":[]}""", "waiting")]
    public void StopHookIgnoresCompletedOrStoppedBackgroundTasks(string input, string expected)
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory("bs-stop421").FullName;
        try
        {
            var log = Path.Combine(dir, "t.log");
            var hook = JsonDocument.Parse(TabSession.HooksJson(log)).RootElement.GetProperty("hooks").GetProperty("Stop")[0]
                .GetProperty("hooks")[0].GetProperty("command").GetString()!;
            var psi = new System.Diagnostics.ProcessStartInfo("sh") { RedirectStandardInput = true, WorkingDirectory = dir };
            TestShell.Configure(psi, dir);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(hook);
            using var p = System.Diagnostics.Process.Start(psi)!;
            try
            {
                p.StandardInput.Write(input);
                p.StandardInput.Close();
                Assert.True(p.WaitForExit(10000));
            }
            finally { if (!p.HasExited) p.Kill(entireProcessTree: true); }
            var parts = File.ReadAllText(log).Split(' ', '\n');
            Assert.Equal(expected, parts[1]);
        }
        finally
        {
            TestShell.StopLeftovers(dir);
            Directory.Delete(dir, recursive: true);
        }
    }

    [LinuxFact]
    public void SessionStartHookLogsClearSourceOnClearAndPreservesTranscriptPath()
    {
        if (!OperatingSystem.IsLinux()) return;
        var dir = Directory.CreateTempSubdirectory("bs-clear421").FullName;
        try
        {
            var log = Path.Combine(dir, "t.log");
            var hook = JsonDocument.Parse(TabSession.HooksJson(log)).RootElement.GetProperty("hooks").GetProperty("SessionStart")[0]
                .GetProperty("hooks")[0].GetProperty("command").GetString()!;
            var psi = new System.Diagnostics.ProcessStartInfo("sh") { RedirectStandardInput = true, RedirectStandardOutput = true, WorkingDirectory = dir };
            TestShell.Configure(psi, dir);
            psi.ArgumentList.Add("-c");
            psi.ArgumentList.Add(hook);
            using var p = System.Diagnostics.Process.Start(psi)!;
            try
            {
                p.StandardInput.Write("""{"source":"clear","transcript_path":"/tmp/new-session.jsonl"}""");
                p.StandardInput.Close();
                Assert.True(p.WaitForExit(10000));
            }
            finally { if (!p.HasExited) p.Kill(entireProcessTree: true); }
            Assert.Equal("", p.StandardOutput.ReadToEnd());
            var parsed = TabLog.Parse("1 cli-start\n2 busy\n" + File.ReadAllText(log));
            Assert.Equal(Activity.Idle, parsed.Activity);
            Assert.Equal("/tmp/new-session.jsonl", File.ReadAllText(Path.Combine(dir, "t.transcript")).Trim());
        }
        finally
        {
            TestShell.StopLeftovers(dir);
            Directory.Delete(dir, recursive: true);
        }
    }
}
