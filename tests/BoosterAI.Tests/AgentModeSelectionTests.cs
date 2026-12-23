using BoosterAI;
using Xunit;

/// <summary>Choosing a mode in the list asks first, writes only on yes and reverts on cancel (#187).</summary>
public class AgentModeSelectionTests
{
    private static CliStatus Claude => new("claude", "file", "/sample/claude") { Help = "--permission-mode --dangerously-skip-permissions", Version = "2.1.0" };
    private static AgentModeChoice Yolo(AgentInfo a) => a.ModeChoices.Single(c => c.Mode == AgentMode.Yolo);

    [Fact]
    public Task ConcurrentAgentChangesReadFilesOffTheUiThreadAndKeepBothAliases() => BoosterAI.Tests.UiSession.RunAsync(async () =>
    {
        using var home = new Home();
        var codexHome = Path.Combine(home.Root, ".codex");
        var vm = home.ViewModel();
        vm.CodexHomePath = codexHome;
        var uiThread = Environment.CurrentManagedThreadId;
        var reads = new List<string>();
        vm.ReadModeFile = path =>
        {
            Assert.NotEqual(uiThread, Environment.CurrentManagedThreadId);
            reads.Add(path);
            return File.Exists(path) ? File.ReadAllText(path) : null;
        };
        var claude = new AgentInfo(Claude);
        var codex = new AgentInfo(new CliStatus("codex", "file", "/sample/codex") { Help = "--dangerously-bypass-approvals-and-sandbox" });
        claude.SelectedMode = Yolo(claude);
        codex.SelectedMode = Yolo(codex);
        var first = vm.ChooseAgentModeAsync(claude, _ => Task.FromResult(true));
        var second = vm.ChooseAgentModeAsync(codex, _ => Task.FromResult(true));
        Assert.All(await Task.WhenAll(first, second), result => Assert.True(result));
        Assert.Equal(2, reads.Count(path => path == home.Bashrc));
        Assert.Contains(Path.Combine(codexHome, CodexConfig.FileName), reads);
        var aliases = File.ReadAllText(home.Bashrc);
        Assert.Contains("alias claude", aliases);
        Assert.Contains("alias codex", aliases);
        Assert.True(claude.CanSelectMode);
        Assert.True(codex.CanSelectMode);
    });

    [Fact]
    public async Task AChangedSelectionCannotUseConfirmationForAnotherMode()
    {
        using var home = new Home();
        var vm = home.ViewModel();
        var agent = new AgentInfo(Claude with { Help = "--permission-mode acceptEdits --dangerously-skip-permissions" });
        agent.SelectedMode = agent.ModeChoices.Single(c => c.Mode == AgentMode.AutoApprove);
        var confirmed = await vm.ChooseAgentModeAsync(agent, _ =>
        {
            Assert.False(agent.CanSelectMode);
            agent.SelectedMode = Yolo(agent);
            return Task.FromResult(true);
        });
        Assert.False(confirmed);
        Assert.False(File.Exists(home.Bashrc));
        Assert.True(agent.CanSelectMode);
    }

    private sealed class Home : IDisposable
    {
        public string Root { get; } = Directory.CreateTempSubdirectory("booster-mode-select-").FullName;
        public string Bashrc => Path.Combine(Root, ".bashrc");
        public MainViewModel ViewModel() => new(new AppConfig()) { PermissionConfigPath = Bashrc };
        public void Dispose() => Directory.Delete(Root, true);
    }

    [Fact]
    public async Task ConfirmedSelectionWrites()
    {
        using var home = new Home();
        var vm = home.ViewModel();
        var agent = new AgentInfo(Claude);
        agent.SelectedMode = Yolo(agent);
        var asked = 0;
        Assert.True(await vm.ChooseAgentModeAsync(agent, _ => { asked++; return Task.FromResult(true); }));
        Assert.Equal(1, asked);
        Assert.Contains("alias claude", File.ReadAllText(home.Bashrc));
        Assert.False(agent.ModeChangePending);
    }

    [Fact]
    public async Task CancelledSelectionWritesNothingAndRevertsTheList()
    {
        using var home = new Home();
        var vm = home.ViewModel();
        var agent = new AgentInfo(Claude);
        var effective = agent.SelectedMode;
        agent.SelectedMode = Yolo(agent);
        var asked = 0;
        // The revert changes the selection again; that must not ask a second time.
        agent.PropertyChanged += async (_, e) =>
        {
            if (e.PropertyName == nameof(AgentInfo.SelectedMode)) await vm.ChooseAgentModeAsync(agent, _ => { asked++; return Task.FromResult(false); });
        };
        Assert.False(await vm.ChooseAgentModeAsync(agent, _ => { asked++; return Task.FromResult(false); }));
        Assert.Equal(1, asked);
        Assert.Equal(effective, agent.SelectedMode);
        Assert.False(File.Exists(home.Bashrc));
    }

    [Fact]
    public async Task SelectionEqualToTheCurrentModeAndRefreshesOpenNoDialog()
    {
        using var home = new Home();
        var vm = home.ViewModel();
        var agent = new AgentInfo(Claude);
        var asked = 0;
        Task<bool> Ask(AgentInfo _) { asked++; return Task.FromResult(true); }
        // Initial binding: the list shows the current mode.
        Assert.False(await vm.ChooseAgentModeAsync(agent, Ask));
        // A background refresh resets the facts and selection programmatically.
        agent.RefreshDetection(Claude with { Version = "2.1.1" }, true);
        Assert.False(await vm.ChooseAgentModeAsync(agent, Ask));
        Assert.Equal(0, asked);
        Assert.False(File.Exists(home.Bashrc));
    }

    [Fact]
    public async Task NoSecondDialogWhileOneIsOpen()
    {
        using var home = new Home();
        var vm = home.ViewModel();
        var agent = new AgentInfo(Claude);
        agent.SelectedMode = Yolo(agent);
        var gate = new TaskCompletionSource<bool>();
        var first = vm.ChooseAgentModeAsync(agent, _ => gate.Task);
        Assert.True(agent.ModeChangePending);
        Assert.False(await vm.ChooseAgentModeAsync(agent, _ => throw new InvalidOperationException("second dialog")));
        gate.SetResult(false);
        Assert.False(await first);
    }
}
