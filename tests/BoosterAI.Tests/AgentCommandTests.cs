using System.Diagnostics;
using System.Text.Json;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;
using Activity = BoosterAI.Activity;

namespace BoosterAI.Tests;

/// <summary>
/// "Skicka till agenten" in the usage detail view (#353): which tabs take a command and when, what is typed, the queue until idle, the
/// receipt, the withdrawn request, the disabled box with its explanation, and Enter / Shift+Enter / Backspace in the box.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class AgentCommandTests : IDisposable
{
    private static readonly TabConfig Claude = new() { Name = "Atlas", Llm = "claude" };
    private static readonly long Idle = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds();
    private static readonly TabLog Ready = new(42, 123, true, null, false, Activity: Activity.Idle)
    { BusyAt = Idle - 1000, IdleAt = Idle, InputReady = true, InputReadyAt = Idle - 60000, InputProtocol = 2 };

    private readonly string _root = Directory.CreateTempSubdirectory("booster-command").FullName;
    private readonly string _language = Loc.Language;

    public AgentCommandTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("sv");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestShell.StopLeftovers(_root);
        Directory.Delete(_root, true);
    }

    private static CommandAvailability Check(TabLog? log = null, TabConfig? tab = null, TabState? state = TabState.Running,
        Activity activity = Activity.Idle, bool pending = false, bool restarting = false, bool closing = false) =>
        AgentCommand.Check(tab ?? Claude, state, activity, pending, restarting, closing, log ?? Ready);

    [Fact]
    public void OnlyAnIdleClaudeUnderBsPtyWithNothingWaitingTakesACommandNow()
    {
        Assert.Equal(CommandAvailability.Ready, Check());
        // A turn, background work, the tab's processes working, or hooks that said nothing: wait for the next idle.
        Assert.Equal(CommandAvailability.Busy, Check(Ready with { Activity = Activity.Busy }));
        Assert.Equal(CommandAvailability.Busy, Check(Ready with { Activity = Activity.Unknown }));
        Assert.Equal(CommandAvailability.Busy, Check(activity: Activity.Working));
        Assert.Equal(CommandAvailability.Busy, Check(activity: Activity.Unknown));
        // A permission prompt (#295) always wins, even if a stale idle came before it.
        Assert.Equal(CommandAvailability.Approval, Check(Ready with { ApprovalAt = Idle + 5 }));
        Assert.Equal(CommandAvailability.Approval, Check(Ready with { ApprovalAt = Idle + 5, Activity = Activity.Busy }));
        // A key in the tab after the turn before this idle began: a draft may sit in the prompt.
        Assert.Equal(CommandAvailability.Typed, Check(Ready with { InputTypedAt = Idle - 500 }));
        Assert.Equal(CommandAvailability.Ready, Check(Ready with { InputTypedAt = Idle - 1500 }));
        // A session that has run no turn yet (#315 "ready"): keys since bs_pty became ready count.
        var fresh = Ready with { BusyAt = null, IdleAt = null };
        Assert.Equal(CommandAvailability.Ready, Check(fresh));
        Assert.Equal(fresh.InputReadyAt, AgentCommand.Since(fresh));
        Assert.Equal(CommandAvailability.Typed, Check(fresh with { InputTypedAt = fresh.InputReadyAt + 1 }));
        Assert.Equal(Idle - 1000, AgentCommand.Since(Ready));
        // A claude without input requests (started before #353 without auto-clear or orchestra, or an older bs_pty): restart it.
        Assert.Equal(CommandAvailability.NeedsRestart, Check(Ready with { InputReady = false }));
        Assert.Equal(CommandAvailability.NeedsRestart, Check(Ready with { InputProtocol = 0 }));
        Assert.Equal(CommandAvailability.Starting, Check(Ready with { CliStarted = false }));
        Assert.Equal(CommandAvailability.Starting, Check(state: TabState.Starting));
        Assert.Equal(CommandAvailability.Restarting, Check(pending: true));
        Assert.Equal(CommandAvailability.Restarting, Check(restarting: true));
        Assert.Equal(CommandAvailability.Exited, Check(closing: true));
        Assert.Equal(CommandAvailability.Exited, Check(Ready with { CliExit = 0 }));
        foreach (var state in new[] { TabState.CliExited, TabState.CliMissing, TabState.Closed, TabState.Lost, TabState.Denied })
            Assert.Equal(CommandAvailability.Exited, Check(state: state));
        Assert.Equal(CommandAvailability.NotStarted, Check(state: null));
        Assert.Equal(CommandAvailability.NotStarted, AgentCommand.Check(null, TabState.Running, Activity.Idle, false, false, false, Ready));
        // Unsupported tabs: Run once, shells and every agent without busy/idle/approval hooks.
        Assert.Equal(CommandAvailability.RunOnce, Check(tab: Claude.WithOnce()));
        Assert.Equal(CommandAvailability.Shell, Check(tab: new TabConfig { Llm = Catalog.ShellOnly }));
        foreach (var llm in new[] { "codex", "agy", "aider", "interpreter", "openhands" })
            Assert.Equal(CommandAvailability.Unsupported, Check(tab: new TabConfig { Llm = llm }));
        Assert.True(AgentCommand.Accepts(CommandAvailability.Busy));
        Assert.False(AgentCommand.Accepts(CommandAvailability.NeedsRestart));
    }

    [Fact]
    public void ARequestWaitsForTwoQuietSecondsOfOutput()
    {
        var now = DateTime.UtcNow;
        Assert.True(AgentCommand.Due(CommandAvailability.Ready, Ready, now.AddSeconds(-3), now));
        Assert.False(AgentCommand.Due(CommandAvailability.Ready, Ready, now.AddSeconds(-1), now));
        Assert.False(AgentCommand.Due(CommandAvailability.Ready, Ready, null, now));
        Assert.False(AgentCommand.Due(CommandAvailability.Busy, Ready, now.AddSeconds(-3), now));
        // The idle itself counts as output: claude redraws after its Stop hook.
        var justIdle = Ready with { IdleAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() };
        Assert.False(AgentCommand.Due(CommandAvailability.Ready, justIdle, now.AddMinutes(-5), now));
    }

    [Fact]
    public void TheTextIsTypedAsKeysWithLineBreaksAsLfAndNoControlCharacters()
    {
        Assert.Equal("/compact\r", AgentCommand.Prepare("/compact"));
        Assert.Equal("first line\nsecond line\r", AgentCommand.Prepare("first line\r\nsecond line\n\n"));
        Assert.Equal("a\nb\r", AgentCommand.Prepare("a\rb"));
        // Escape, Ctrl+C and the like are removed: the text can never act as keys (a bracketed paste end, an interrupt ...).
        Assert.Equal("x[201~ y\r", AgentCommand.Prepare("x\u001b[201~\u0003\ty"));
        Assert.Null(AgentCommand.Prepare("  \n\r "));
        Assert.Null(AgentCommand.Prepare("\u001b\u0003"));
        Assert.Null(AgentCommand.Prepare(null));
        Assert.Equal(AgentCommand.MaxLength + 1, AgentCommand.Prepare(new string('a', 9000))!.Length);
    }

    /// <summary>A claude row with a session and track whose log the test writes; the poll's reading is fed by hand.</summary>
    private (MainViewModel Vm, TabViewModel Row, string Path) Row(string log, DateTime? output = null)
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = "Atlas", Llm = "claude" }] });
        var row = vm.Tabs[0];
        row.LaunchedAs = Claude;
        row.Session = new TabSession(_root, DateTime.UtcNow);
        row.Track = row.Session.NewTrack()!;
        var path = Path.Combine(row.Session.Directory, row.Track.Id);
        File.WriteAllText(path + ".log", log);
        File.WriteAllText(path + ".timing", "output");
        File.SetLastWriteTimeUtc(path + ".timing", output ?? DateTime.UtcNow.AddMinutes(-1));
        Poll(vm, row);
        return (vm, row, path);
    }

    private static void Poll(MainViewModel vm, TabViewModel row)
    {
        var log = row.Session!.ReadLog(row.TrackId!);
        row.SetState(TabState.Running, null, activity: log?.Activity ?? Activity.Unknown);
        row.RefreshInputState(log, row.Session.LastOutput(row.TrackId!));
        vm.AdvanceCommand(row, row.TrackId!, log, row.Session.LastOutput(row.TrackId!));
    }

    private static string IdleLog => $"1 cli-start\n2 input-ready protocol=2\n{Idle - 1000} busy\n{Idle} idle\n";

    [Fact]
    public void AnIdleTabGetsTheRequestAtOnceAndTheReceiptEmptiesTheBox()
    {
        var (vm, row, path) = Row(IdleLog);
        var model = new UsageDetailViewModel(vm, row) { CommandText = "Hej\nagent" };
        Assert.True(model.CommandEnabled);
        Assert.True(model.CommandSendsNow);
        Assert.Equal(Loc.Get("usage.detail.command.send"), model.CommandButtonText);
        Assert.True(model.SendCommand());
        Assert.Equal(CommandPhase.Sending, row.CommandToAgent.Phase);
        Assert.False(model.CommandEnabled);
        Assert.False(model.SendCommand());
        using (var request = JsonDocument.Parse(File.ReadAllText(path + ".input")))
        {
            Assert.Equal("Hej\nagent\r", request.RootElement.GetProperty("text").GetString());
            Assert.Equal(AgentCommand.Kind, request.RootElement.GetProperty("kind").GetString());
            Assert.Equal(Idle - 1000, request.RootElement.GetProperty("since").GetInt64());
            Assert.Equal(Idle, request.RootElement.GetProperty("idle").GetInt64());
        }
        // bs_pty takes the file (and deletes it) and logs its receipt.
        File.Delete(path + ".input");
        File.AppendAllText(path + ".log", $"{Idle + 3000} input-sent kind=command idle={Idle}\n");
        Poll(vm, row);
        Assert.Equal(CommandPhase.Sent, row.CommandToAgent.Phase);
        Assert.Equal("", model.CommandText);
        Assert.True(model.CommandReceiptOk);
        Assert.StartsWith("Skickad kl. ", model.CommandReceipt);
        Assert.Null(row.CommandToAgent.Text);
        // A command is not a clear: auto-clear's status does not claim it.
        Assert.Null(AutoClear.ClearedAt(row.InputLog));
        model.Dispose();
    }

    [Fact]
    public void ABusyTabQueuesUntilIdleAndASkippedCommandReturnsToTheBox()
    {
        var (vm, row, path) = Row(IdleLog + $"{Idle + 10} busy\n");
        var model = new UsageDetailViewModel(vm, row) { CommandText = "/compact" };
        Assert.Equal(CommandAvailability.Busy, model.CommandAvailability);
        Assert.Equal(Loc.Get("usage.detail.command.queue"), model.CommandButtonText);
        Assert.True(model.CommandHintWarns);
        Assert.True(model.SendCommand());
        Assert.Equal(CommandPhase.Queued, row.CommandToAgent.Phase);
        Assert.True(model.CanCancelCommand);
        Assert.Equal(Loc.Get("usage.detail.command.queued"), model.CommandReceipt);
        Assert.False(File.Exists(path + ".input"));
        // A permission prompt in the turn: still nothing written.
        File.AppendAllText(path + ".log", $"{Idle + 20} approval msg=\n");
        Poll(vm, row);
        Assert.Equal(CommandAvailability.Approval, model.CommandAvailability);
        Assert.False(File.Exists(path + ".input"));
        // The turn ends: the request goes out once the output has been quiet (the idle line is two seconds old here).
        var idle2 = DateTimeOffset.UtcNow.AddSeconds(-3).ToUnixTimeMilliseconds();
        File.AppendAllText(path + ".log", $"{Idle + 30} resumed\n{idle2} idle\n");
        Poll(vm, row);
        Assert.Equal(CommandPhase.Sending, row.CommandToAgent.Phase);
        Assert.True(File.Exists(path + ".input"));
        // bs_pty found a key pressed meanwhile and skipped it: the text comes back and the reason shows.
        File.Delete(path + ".input");
        model.CommandText = "";
        File.AppendAllText(path + ".log", $"{idle2 + 900} input-skipped reason=typed kind=command idle={idle2}\n");
        Poll(vm, row);
        Assert.Equal(CommandPhase.Skipped, row.CommandToAgent.Phase);
        Assert.Equal("/compact", model.CommandText);
        Assert.True(model.CommandReceiptWarns);
        Assert.Equal(Loc.Get("usage.detail.command.skipped.typed"), model.CommandReceipt);
        model.Dispose();
    }

    [Fact]
    public void ACommandThatWasNotTypedWhileTheViewWasClosedIsBackInTheBoxWhenItOpensAgain()
    {
        var (vm, row, path) = Row(IdleLog + $"{Idle + 10} busy\n");
        var model = new UsageDetailViewModel(vm, row) { CommandText = "/compact" };
        Assert.True(model.SendCommand());
        model.Dispose();
        // Still queued: the box waits empty for the outcome.
        model = new UsageDetailViewModel(vm, row);
        Assert.Equal("", model.CommandText);
        Assert.True(model.CanCancelCommand);
        model.Dispose();
        // The CLI ends while the view is closed (#356).
        File.AppendAllText(path + ".log", $"{Idle + 20} cli-exit rc=0\n");
        Poll(vm, row);
        Assert.Equal(CommandPhase.Cancelled, row.CommandToAgent.Phase);
        model = new UsageDetailViewModel(vm, row);
        Assert.Equal(Loc.Get("usage.detail.command.cancelled.gone"), model.CommandReceipt);
        Assert.Equal("/compact", model.CommandText);
        Assert.Null(row.CommandToAgent.Text);
        model.Dispose();
    }

    [Fact]
    public void ACommandTypedWhileTheViewWasClosedStaysOutOfTheBox()
    {
        var (vm, row, path) = Row(IdleLog);
        var model = new UsageDetailViewModel(vm, row) { CommandText = "/compact" };
        Assert.True(model.SendCommand());
        model.Dispose();
        File.Delete(path + ".input");
        File.AppendAllText(path + ".log", $"{Idle + 3000} input-sent kind=command idle={Idle}\n");
        Poll(vm, row);
        Assert.Equal(CommandPhase.Sent, row.CommandToAgent.Phase);
        model = new UsageDetailViewModel(vm, row);
        Assert.Equal("", model.CommandText);
        model.Dispose();
    }

    [Fact]
    public void AQueuedCommandCanBeCancelledAndIsDroppedWhenTheTabCanNoLongerTakeIt()
    {
        var (vm, row, path) = Row(IdleLog + $"{Idle + 10} busy\n");
        var model = new UsageDetailViewModel(vm, row) { CommandText = "status?" };
        Assert.True(model.SendCommand());
        model.CancelCommand();
        Assert.Equal(CommandPhase.Cancelled, row.CommandToAgent.Phase);
        Assert.True(model.CommandEnabled);
        Assert.True(model.SendCommand());
        File.AppendAllText(path + ".log", $"{Idle + 20} cli-exit rc=0\n");
        Poll(vm, row);
        Assert.Equal(CommandPhase.Cancelled, row.CommandToAgent.Phase);
        Assert.Equal("gone", row.CommandToAgent.Reason);
        Assert.False(File.Exists(path + ".input"));
        Assert.Equal("status?", model.CommandText);
        model.Dispose();
    }

    [Fact]
    public void ARequestWithoutReceiptIsWithdrawnSoItsTextDoesNotStayOnDisk()
    {
        var (vm, row, path) = Row(IdleLog);
        var ticks = 1000L;
        vm.CommandTicks = () => ticks;
        var model = new UsageDetailViewModel(vm, row) { CommandText = "hemlig text" };
        Assert.True(model.SendCommand());
        Assert.True(File.Exists(path + ".input"));
        ticks += 5000;
        Poll(vm, row);
        Assert.Equal(CommandPhase.Sending, row.CommandToAgent.Phase);
        ticks += (long)AgentCommand.ReceiptTimeout.TotalMilliseconds;
        Poll(vm, row);
        Assert.Equal(CommandPhase.NoReceipt, row.CommandToAgent.Phase);
        Assert.True(row.CommandToAgent.Withdrawn);
        Assert.False(File.Exists(path + ".input"));
        Assert.Equal(Loc.Get("usage.detail.command.noreceipt.withdrawn"), model.CommandReceipt);
        // Nothing in the tab's folder holds the text.
        foreach (var file in Directory.GetFiles(Path.GetDirectoryName(path)!))
            Assert.DoesNotContain("hemlig", File.ReadAllText(file));
        // Another kind's request is never withdrawn.
        Assert.True(row.Session!.TryRequestInput(row.TrackId!, 1, AutoClear.Command, row.InputLog!, "clear"));
        Assert.False(row.Session.WithdrawInput(row.TrackId!, AgentCommand.Kind));
        Assert.True(File.Exists(path + ".input"));
        model.Dispose();
    }

    [Fact]
    public void UnsupportedTabsShowADisabledBoxWithTheReason()
    {
        string Hint(TabConfig tab, TabState state, string log, out bool enabled)
        {
            var (vm, row, _) = Row(log);
            row.LaunchedAs = tab;
            row.SetState(state, state == TabState.CliExited ? 0 : null, activity: Activity.Idle);
            var model = new UsageDetailViewModel(vm, row) { CommandText = "x" };
            enabled = model.CommandEnabled;
            Assert.Equal(enabled, model.CanSendCommand);
            var hint = model.CommandHint;
            // A disabled box shows Skicka, never Köa.
            if (!enabled) Assert.Equal(Loc.Get("usage.detail.command.send"), model.CommandButtonText);
            Assert.Equal(enabled, model.SendCommand());
            model.Dispose();
            return hint;
        }
        Assert.Equal(Loc.Format("usage.detail.command.unsupported", Loc.Display("llm", "codex")), Hint(new TabConfig { Llm = "codex" }, TabState.Running, IdleLog, out var e1));
        Assert.False(e1);
        Assert.Equal(Loc.Get("usage.detail.command.shell"), Hint(new TabConfig { Llm = Catalog.ShellOnly }, TabState.Running, IdleLog, out var e2));
        Assert.False(e2);
        Assert.Equal(Loc.Get("usage.detail.command.once"), Hint(Claude.WithOnce(), TabState.Running, IdleLog, out var e3));
        Assert.False(e3);
        Assert.Equal(Loc.Get("usage.detail.command.exited"), Hint(Claude, TabState.CliExited, IdleLog, out var e4));
        Assert.False(e4);
        // A claude started in focus mode (before #353, without auto-clear or orchestra): "Starta om fliken ...".
        Assert.Equal("Starta om fliken för att kunna skicka kommandon.", Hint(Claude, TabState.Running, $"1 cli-start\n{Idle} idle\n", out var e5));
        Assert.False(e5);
        Assert.Equal(Loc.Get("usage.detail.command.ready"), Hint(Claude, TabState.Running, IdleLog, out var e6));
        Assert.True(e6);
    }

    [Fact]
    public void EnterSendsShiftEnterIsANewLineAndBackspaceStaysInTheBox()
    {
        var result = UiSession.Run(() =>
        {
            Loc.Use("sv");
            var (vm, row, path) = Row(IdleLog);
            var model = new UsageDetailViewModel(vm, row);
            var view = new UsageDetailView { DataContext = model };
            var back = 0;
            view.BackRequested += () => back++;
            var window = new Window { Width = 900, Height = 1400, Content = view };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                var box = view.GetVisualDescendants().OfType<TextBox>().Single(b => b.Name == "CommandBox");
                Assert.True(box.IsEffectivelyEnabled);
                box.Focus();
                window.KeyTextInput("ab");
                window.KeyPress(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
                window.KeyRelease(Key.Back, RawInputModifiers.None, PhysicalKey.Backspace, null);
                window.KeyTextInput("c");
                window.KeyPress(Key.Enter, RawInputModifiers.Shift, PhysicalKey.Enter, null);
                window.KeyRelease(Key.Enter, RawInputModifiers.Shift, PhysicalKey.Enter, null);
                window.KeyTextInput("d");
                Dispatcher.UIThread.RunJobs();
                var typed = model.CommandText;
                var fileBefore = File.Exists(path + ".input");
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                Dispatcher.UIThread.RunJobs();
                var sent = File.Exists(path + ".input") ? JsonDocument.Parse(File.ReadAllText(path + ".input")).RootElement.GetProperty("text").GetString() : null;
                return (typed, fileBefore, sent, back, model.CommandText, box.IsEffectivelyEnabled, path);
            }
            finally { window.Close(); model.Dispose(); }
        });
        Assert.Equal(0, result.back);
        File.Delete(result.path + ".input");
        Assert.Equal("ac" + Environment.NewLine + "d", result.typed);
        Assert.False(result.fileBefore);
        Assert.Equal("ac\nd\r", result.sent);
        // Kept (disabled) until the receipt says it was typed.
        Assert.Equal(result.typed, result.Item5);
        Assert.False(result.Item6);
        Assert.True(UsageDetailView.SendsOn(Key.Enter, KeyModifiers.None));
        Assert.False(UsageDetailView.SendsOn(Key.Enter, KeyModifiers.Shift));
    }
}

/// <summary>
/// The command's way through a real bs_pty (#353), as the other input requests are tested (OrchestraReloadPtyTests): a claude tab
/// without auto-clear or orchestra now starts with input requests, a multi-line command reaches the CLI with its line break as LF and
/// one final Enter, and nothing is typed while a key is newer than since, a permission prompt waits or a turn runs. The request file
/// is gone after the pickup and neither the tab log nor any other file keeps the text.
/// </summary>
public class AgentCommandPtyTests
{
    [Theory]
    [InlineData("valid")]
    [InlineData("fresh")]
    [InlineData("draft")]
    [InlineData("approval")]
    [InlineData("busy")]
    public async Task ACommandReachesTheCliOnlyWhileItIsIdleAndUntouched(string mode)
    {
        if (!OperatingSystem.IsLinux() || !File.Exists("/usr/bin/script")) return;
        var root = Directory.CreateTempSubdirectory("booster-command-pty").FullName;
        var session = new TabSession(root, DateTime.UtcNow);
        var track = session.NewTrack()!; // No auto-clear, no orchestra: #353 alone enables the input channel for claude.
        var tab = new TabConfig { Name = "command-pty-" + Guid.NewGuid().ToString("N"), Llm = "claude", Directory = session.Directory };
        var script = Launcher.TabScript(tab, track: track);
        Assert.Contains("' input && ", script);
        // The stub claude records every line it reads (a cooked terminal turns the final CR into a line end) and the raw bytes.
        var body = "claude() { printf '%s\\n' \"$BASHPID\" > cli-pid; while IFS= read -r l; do printf '%s\\n' \"$l\" >> received; done; }\nexport -f claude\n" + script;
        var psi = new ProcessStartInfo("script") { RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        psi.ArgumentList.Add("-qefc");
        psi.ArgumentList.Add("bash --noprofile --norc -ic '" + body.Replace("'", "'\\''") + "'");
        psi.ArgumentList.Add("/dev/null");
        TestShell.Configure(psi, root);
        using var process = Process.Start(psi)!;
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        var logPath = Path.Combine(session.Directory, track.Id + ".log");
        var received = Path.Combine(session.Directory, "received");
        var request = Path.Combine(session.Directory, track.Id + ".input");
        string Lines() => File.Exists(received) ? File.ReadAllText(received) : "";
        const string secret = "Sammanfatta grenen";
        try
        {
            Assert.True(SpinWait.SpinUntil(() =>
                session.ReadLog(track.Id) is { InputProtocol: 2 } && File.Exists(Path.Combine(session.Directory, "cli-pid"))
                && File.ReadAllText(Path.Combine(session.Directory, "cli-pid")).EndsWith('\n'), 30000));
            var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            // What claude's hooks log: a finished turn, or ("fresh") a session that has run no turn yet (#315).
            File.AppendAllText(logPath, mode == "fresh" ? $"{now} ready\n" : $"{now - 1} busy\n{now} idle\n");
            if (mode == "draft")
            {
                process.StandardInput.Write("draft");
                process.StandardInput.Flush();
                Assert.True(SpinWait.SpinUntil(() => session.ReadLog(track.Id)!.InputTypedAt is not null, 30000));
            }
            var expected = session.ReadLog(track.Id)!;
            var since = AgentCommand.Since(expected);
            if (mode == "draft") since = Math.Min(since, expected.InputTypedAt!.Value - 1);
            if (mode == "approval") File.AppendAllText(logPath, $"{now + 1} approval msg=\n");
            if (mode == "busy") File.AppendAllText(logPath, $"{now + 1} busy\n");
            // bs_pty types a command only after two quiet seconds of output, as the reload.
            await Task.Delay(2100);
            Assert.True(session.TryRequestInput(track.Id, since, AgentCommand.Prepare(secret + "\nrad två")!, expected, AgentCommand.Kind));
            int Count(string what) => File.ReadAllLines(logPath).Count(l => l.Contains(what, StringComparison.Ordinal));
            Assert.True(SpinWait.SpinUntil(() => Count(" input-sent kind=command") + Count(" input-skipped") > 0, 30000), File.ReadAllText(logPath));
            Assert.False(File.Exists(request));
            if (mode is "valid" or "fresh")
            {
                Assert.True(SpinWait.SpinUntil(() => Lines() == secret + "\nrad två\n", 30000), Lines());
                var log = session.ReadLog(track.Id)!;
                Assert.True(log is { InputSent: true, InputKind: AgentCommand.Kind, InputReason: null });
            }
            else
            {
                var reason = mode == "draft" ? "typed" : "stale";
                Assert.Contains($" input-skipped reason={reason} kind=command", File.ReadAllText(logPath));
                Assert.Equal(reason, session.ReadLog(track.Id)!.InputReason);
                await Task.Delay(600);
                Assert.Equal("", Lines());
            }
            // Only the terminal shows the text: the tab's files (log, timing, settings ...) do not hold it. The mirror (#366) is the
            // terminal's own copy and lives only as long as the tab.
            var screen = Path.Combine(session.Directory, TabMirror.ScreenFile(track.Id));
            foreach (var file in Directory.GetFiles(session.Directory).Where(f => Path.GetFileName(f) != "received" && f != screen))
                Assert.DoesNotContain(secret, File.ReadAllText(file));
            var shell = session.ReadLog(track.Id)!;
            Launcher.RunTabControl(Launcher.CloseTabScript(shell.Pid!.Value, shell.StartTime!.Value), "Ubuntu");
            Assert.True(process.WaitForExit(30000));
            Assert.False(File.Exists(screen));
        }
        finally
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
            await Task.WhenAll(stdout, stderr).WaitAsync(TimeSpan.FromSeconds(10));
            TestShell.StopLeftovers(root);
            Directory.Delete(root, true);
        }
    }
}
