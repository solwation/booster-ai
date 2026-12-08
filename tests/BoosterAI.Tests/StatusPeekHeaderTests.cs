using Avalonia.Controls;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>
/// The redesigned upper section of <see cref="StatusPeekView"/> (#420):
/// tab colour stripe and title with right-aligned status chip, agent/account/model row matching the CLI window title bar,
/// and separate explanation and load bar.
/// </summary>
[Collection(ConfigFileCollection.Name)]
public sealed class StatusPeekHeaderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("bs-peek-header").FullName;
    private readonly string _language = Loc.Language;

    public StatusPeekHeaderTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        Loc.Use("en");
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    [Fact]
    public void StatusPeekHeaderMatchesCliAgentModelConventionAndSeparatesLoadFromExplanation()
    {
        var (title, status, agent, accountVisible, accountText, sepVisible, modelText,
            explanation, loadVisible, loadText, shellSepVisible, shellAccountVisible) = UiSession.Run(() =>
        {
            var vm = new MainViewModel(new AppConfig
            {
                DefaultAccountNames = { ["claude"] = "Private" },
                Accounts = [new() { Id = "claude-work", Agent = "claude", Name = "Work", Directory = "~/.claude-work" }],
                Tabs =
                [
                    new() { Name = "Atlas", Directory = "/srv/atlas", Llm = "claude", Model = "claude-opus-5-5", Enabled = true },
                    new() { Name = "Shell", Directory = "/srv/shell", Llm = Catalog.ShellOnly, Enabled = true },
                ],
            });
            var claude = vm.Tabs[0];
            claude.Cpu.Update(new CpuSample(0.35, "node", 0.35), DateTime.UtcNow);
            claude.Cpu.Update(new CpuSample(0.35, "node", 0.35), DateTime.UtcNow);
            claude.SetState(TabState.Running, null, activity: Activity.Working);
            claude.SetCpuLevel(CpuLevel.Medium, 0.9, 1L << 30);

            var shell = vm.Tabs[1];
            shell.SetState(TabState.Running, null, activity: Activity.Idle);

            var view = new StatusPeekView { DataContext = claude };
            var window = new Window { Width = 600, Height = 500, Content = view };
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();

                var t = view.FindControl<TextBlock>("PeekTitleText")!.Text;
                var st = view.FindControl<TextBlock>("PeekStatusText")!.Text;
                var ag = view.FindControl<TextBlock>("PeekAgentNameText")!.Text;
                var accPill = view.FindControl<Border>("PeekAccountPill")!;
                var accText = view.FindControl<TextBlock>("PeekAccountTextBlock")!.Text;
                var sep = view.FindControl<TextBlock>("PeekModelSeparator")!;
                var mod = view.FindControl<TextBlock>("PeekModelTextBlock")!.Text;
                var exp = view.FindControl<TextBlock>("PeekExplanationText")!.Text;
                var loadBar = view.FindControl<Border>("PeekLoadBar")!;
                var load = view.FindControl<TextBlock>("PeekLoadText")!.Text;

                var accVis = accPill.IsVisible;
                var sepVis = sep.IsVisible;
                var ldVis = loadBar.IsVisible;

                // Switch DataContext to shell tab: no model separator and no account pill.
                view.DataContext = shell;
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var shSepVis = sep.IsVisible;
                var shAccVis = accPill.IsVisible;

                return (t, st, ag, accVis, accText, sepVis, mod, exp, ldVis, load, shSepVis, shAccVis);
            }
            finally { window.Close(); }
        });

        Assert.Equal("Atlas", title);
        Assert.Equal(Loc.Get("tabstate.working"), status);
        Assert.Equal("claude", agent);
        Assert.True(accountVisible);
        Assert.Equal("Private", accountText);
        Assert.True(sepVisible);
        Assert.Equal("claude-opus-5-5", modelText);
        Assert.Contains("node", explanation);
        Assert.DoesNotContain("Load:", explanation);
        Assert.True(loadVisible);
        Assert.Contains("CPU 90", loadText);
        Assert.False(shellSepVisible);
        Assert.False(shellAccountVisible);
    }
}
