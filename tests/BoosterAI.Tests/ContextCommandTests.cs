using System.Text.Json;
using BoosterAI;
using Xunit;
using Activity = BoosterAI.Activity;

/// <summary>The terminal view's Rensa and Sammanfatta buttons (#390).</summary>
public class ContextCommandTests
{
    private static readonly TabConfig Claude = new() { Llm = "claude" };
    private static readonly long Idle = DateTimeOffset.UtcNow.AddMinutes(-1).ToUnixTimeMilliseconds();
    private static readonly TabLog Ready = new(42, 123, true, null, false, Activity: Activity.Idle)
    { BusyAt = Idle - 1000, IdleAt = Idle, InputReady = true, InputReadyAt = Idle - 2000, InputProtocol = 2 };

    private static ContextCommand.Block Check(TabLog? log = null, TabConfig? tab = null, Activity activity = Activity.Idle,
        TabState state = TabState.Running, bool pending = false, bool closing = false) =>
        ContextCommand.Check(tab ?? Claude, state, activity, pending, closing, log ?? Ready);

    [Fact]
    public void CommandTextIsTheCommandThenEnter()
    {
        Assert.Equal("/clear\r", ContextCommand.Clear);
        Assert.Equal(AutoClear.Command, ContextCommand.Clear);
        Assert.Equal("/compact\r", ContextCommand.Compact);
    }

    [Fact]
    public void EnabledForAnIdleClaudeUnderBsPty() => Assert.Equal(ContextCommand.Block.None, Check());

    [Theory]
    [InlineData("codex")]
    [InlineData("agy")]
    public void DisabledForAgentsWithoutHooks(string llm) =>
        Assert.Equal(ContextCommand.Block.Unsupported, Check(tab: new TabConfig { Llm = llm }));

    [Fact]
    public void DisabledWithoutALaunchedTab() =>
        Assert.Equal(ContextCommand.Block.Unsupported, ContextCommand.Check(null, TabState.Running, Activity.Idle, false, false, Ready));

    [Fact]
    public void DisabledWhenTheCliHasExited()
    {
        Assert.Equal(ContextCommand.Block.Exited, Check(Ready with { CliExit = 0 }));
        Assert.Equal(ContextCommand.Block.Exited, Check(Ready with { Exited = true }));
        foreach (var state in new[] { TabState.CliExited, TabState.Closed, TabState.Lost, TabState.NotStarted, TabState.CliMissing })
            Assert.Equal(ContextCommand.Block.Exited, Check(state: state));
    }

    [Fact]
    public void DisabledWhileTheAgentIsBusy()
    {
        Assert.Equal(ContextCommand.Block.Busy, Check(activity: Activity.Busy));
        Assert.Equal(ContextCommand.Block.Busy, Check(activity: Activity.Working));
        Assert.Equal(ContextCommand.Block.Busy, Check(activity: Activity.Watching));
        Assert.Equal(ContextCommand.Block.Busy, Check(Ready with { Activity = Activity.Busy }));
        Assert.Equal(ContextCommand.Block.Busy, Check(Ready with { Activity = Activity.Unknown }));
        Assert.Equal(ContextCommand.Block.Busy, Check(Ready with { ApprovalAt = Idle }));
        Assert.Equal(ContextCommand.Block.Busy, Check(pending: true));
        Assert.Equal(ContextCommand.Block.Busy, Check(closing: true));
    }

    [Fact]
    public void DisabledWhenTheTabIsNotUnderBsPty()
    {
        Assert.Equal(ContextCommand.Block.NoPty, ContextCommand.Check(Claude, TabState.Running, Activity.Idle, false, false, null));
        Assert.Equal(ContextCommand.Block.NoPty, Check(Ready with { InputReady = false }));
        Assert.Equal(ContextCommand.Block.NoPty, Check(Ready with { InputProtocol = 0 }));
    }

    [Fact]
    public void EveryBlockHasATooltip()
    {
        foreach (var block in new[] { ContextCommand.Block.Unsupported, ContextCommand.Block.Exited, ContextCommand.Block.NoPty, ContextCommand.Block.Busy })
        {
            var key = ContextCommand.BlockKey(block);
            Assert.NotEqual(key, Loc.Get(key));
        }
    }

    [Fact]
    public void TheViewModelFollowsTheTabAndDescribesWhyItIsDisabled()
    {
        var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Llm = "claude" }] });
        var row = vm.Tabs[0];
        row.LaunchedAs = Claude;
        var model = new TerminalViewModel(row, () => null);
        model.RefreshContext();
        Assert.False(model.CanSendContext);
        Assert.Equal(Loc.Get("terminal.ctx.exited"), model.ClearTip);
        row.SetState(TabState.Running, null, activity: Activity.Idle);
        row.RefreshInputState(Ready, DateTime.UtcNow);
        model.RefreshContext();
        Assert.True(model.CanSendContext);
        Assert.Equal(Loc.Get("terminal.clear.tip"), model.ClearTip);
        Assert.Equal(Loc.Get("terminal.compact.tip"), model.CompactTip);
        row.SetState(TabState.Running, null, activity: Activity.Busy);
        model.RefreshContext();
        Assert.False(model.CanSendContext);
        Assert.Equal(Loc.Get("terminal.ctx.busy"), model.CompactTip);
        Assert.False(model.SendContext(ContextCommand.Clear, "clear"));
    }

    [LinuxFact(LinuxOnly.FileSystem)]
    public void ClickQueuesExactlyTheCommandTextForTheTab()
    {
        if (!OperatingSystem.IsLinux()) return;
        var root = Directory.CreateTempSubdirectory("booster-context-click").FullName;
        try
        {
            var name = "context-" + Guid.NewGuid().ToString("N");
            var vm = new MainViewModel(new AppConfig { Tabs = [new TabConfig { Name = name, Llm = "claude" }] });
            var row = vm.Tabs[0];
            row.LaunchedAs = Claude;
            row.Session = new TabSession(root, DateTime.UtcNow);
            row.Track = row.Session.NewTrack()!;
            var other = row.Session.NewTrack()!;
            var pid = Environment.ProcessId;
            var start = TabStatus.ParseProcStartTime(File.ReadAllText($"/proc/{pid}/stat"));
            var path = Path.Combine(row.Session.Directory, row.Track.Id);
            File.WriteAllText(path + ".log", $"1 start pid={pid} starttime={start}\n2 cli-start\n3 input-ready protocol=2\n4 busy\n{Idle} idle\n");
            row.SetState(TabState.Running, null, activity: Activity.Idle);
            row.RefreshInputState(row.Session.ReadLog(row.Track.Id), DateTime.UtcNow);

            Assert.True(vm.SendContextCommand(row, ContextCommand.Compact, "compact"));
            var request = JsonDocument.Parse(File.ReadAllText(path + ".input")).RootElement;
            Assert.Equal("/compact\r", request.GetProperty("text").GetString());
            Assert.Equal("compact", request.GetProperty("kind").GetString());
            Assert.False(File.Exists(Path.Combine(row.Session.Directory, other.Id + ".input")));
            Assert.False(vm.SendContextCommand(row, ContextCommand.Clear, "clear")); // the slot is taken: never overwritten

            File.Delete(path + ".input");
            Assert.True(vm.SendContextCommand(row, ContextCommand.Clear, "clear"));
            Assert.Equal("/clear\r", JsonDocument.Parse(File.ReadAllText(path + ".input")).RootElement.GetProperty("text").GetString());

            File.Delete(path + ".input");
            File.AppendAllText(path + ".log", $"{Idle + 1} busy\n");
            Assert.False(vm.SendContextCommand(row, ContextCommand.Clear, "clear")); // the log says it works again
            Assert.False(File.Exists(path + ".input"));
        }
        finally { TestShell.StopLeftovers(root); Directory.Delete(root, true); }
    }
}
