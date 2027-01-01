using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

[Collection(ConfigFileCollection.Name)]
public class WslTabCleanupTests
{
    private const string Dir = "/mnt/c/Example/sessions/20270101-070000";
    private const string Header = "\"wsl.exe\" --cd \"C:\\Example\\\" -d Ubuntu --exec bash -lic \"if . '" + Dir + "/tab-lib.sh' '" + Dir + "' 'tab2' 'Atlas'";
    private static readonly DateTime Now = new(2027, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly long Boot = new DateTimeOffset(Now.AddHours(-2)).ToUnixTimeSeconds();
    private static readonly long Created = Now.AddHours(-5).ToFileTimeUtc();
    private static readonly WslTabCleanup.Client Client = new(10, Created, 11, Created + 100, Header);
    private static readonly TabSession.RunningTab Tab = new(Dir, "tab2", new() { Name = "Atlas" },
        new(420, 42, true, null, false) { CliStartAt = (Boot - 10799) * 1000 }) { ShellAlive = false };

    private static WslTabCleanup.Candidate? Match(WslTabCleanup.Client client, TabSession.RunningTab? tab = null) =>
        WslTabCleanup.Match(client, tab ?? Tab, "Ubuntu", new(Boot, [1, 43]), Now);

    [Fact]
    public void OnlyVerifiedPreviousBootIsAutomatic()
    {
        Assert.True(Match(Client)!.Automatic);
        var ready = Header.Replace("if .", "printf ready > '/mnt/c/Temp/BoosterAI-placement-ab123/real-ready'\nif .");
        Assert.True(Match(Client with { Header = ready })!.Automatic);
        Assert.False(Match(Client with { Created = Now.AddMinutes(-20).ToFileTimeUtc() })!.Automatic);
        Assert.False(Match(Client with { ChildCreated = Now.AddMinutes(-20).ToFileTimeUtc() })!.Automatic);
        Assert.False(Match(Client, Tab with { Log = Tab.Log with { CliStartAt = null } })!.Automatic);
        Assert.Null(Match(Client with { Created = Now.AddSeconds(-30).ToFileTimeUtc() }));
    }

    [Fact]
    public void LiveAndUnidentifiedTabsNeverBecomeCandidates()
    {
        Assert.Null(Match(Client, Tab with { ShellAlive = true }));
        Assert.Null(Match(Client, Tab with { Log = Tab.Log with { Pid = 43 } }));
        Assert.Null(Match(Client, Tab with { Log = Tab.Log with { StartTime = null } }));
        foreach (var header in new[] { Header.Replace("Ubuntu", "Other"), Header.Replace("tab2", "tab20"),
                     Header.Replace("Atlas", "Other"), Header.Replace("sessions", "elsewhere"), Header.Replace("if .", "echo if .") })
            Assert.Null(Match(Client with { Header = header }));
    }

    [Fact]
    public void FailedOrIncompleteChecksCannotProveAbsence()
    {
        Assert.Null(WslTabCleanup.ParseLinux(""));
        Assert.Null(WslTabCleanup.ParseLinux("btime 42\n1\n2"));
        Assert.Null(WslTabCleanup.ParseLinux("btime 42\n2\ncomplete"));
        Assert.Null(WslTabCleanup.ParseLinux("btime 42\n1\nerror\ncomplete"));
        Assert.Contains(420, WslTabCleanup.ParseLinux("btime 42\n1\n420\ncomplete")!.Pids);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RechecksEachDecisionAndProtectsChangedProcesses(bool approve)
    {
        var safe = Match(Client)!;
        var uncertain = safe with { Automatic = false, Client = Client with { Id = 22 } };
        var changed = safe with { Client = Client with { Id = 23 } };
        var calls = 0;
        var closed = new List<int>();
        using var vm = new MainViewModel(new AppConfig { WslDistro = "Ubuntu", Tabs = [] })
        {
            OldWslScan = (_, _) => Task.FromResult<List<WslTabCleanup.Candidate>>(++calls == 1
                ? [safe, uncertain, changed]
                : [safe, uncertain, changed with { Client = changed.Client with { Created = Created + 1000 } }]),
            CloseWslClient = client => { closed.Add(client.Id); return true; },
        };
        await vm.CheckOldWslTabs("Ubuntu");
        Assert.Equal([10], closed);
        Assert.True(vm.HasOldWslTab);
        Assert.Contains("Atlas", vm.OldWslTabTitle);
        Assert.Equal(Loc.Get("oldWsl.risk"), vm.OldWslRisk);
        await vm.DecideOldWslTab(approve);
        Assert.False(vm.HasOldWslTab);
        Assert.Equal(approve ? new[] { 10, 22 } : new[] { 10 }, closed);
        Assert.Equal(approve ? 3 : 2, calls);
    }
}
