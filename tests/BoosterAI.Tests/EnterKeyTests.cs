using System.Net;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>A stray or confirming Enter must not reach a default button that does something else (#747).</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class EnterKeyTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("booster-enter-").FullName;
    private readonly string _language = Loc.Language;

    public EnterKeyTests()
    {
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
        WslConfigFile.UseCustomPath(Path.Combine(_root, ".wslconfig"));
    }

    public void Dispose()
    {
        Loc.Use(_language);
        WslConfigFile.UseCustomPath(null);
        TestFolder.Delete(_root);
    }

    private static void Press(Window window, Key key = Key.Enter, PhysicalKey physical = PhysicalKey.Enter)
    {
        window.KeyPress(key, RawInputModifiers.None, physical, null);
        if (window.IsVisible) window.KeyRelease(key, RawInputModifiers.None, physical, null); // the press may close it
        Dispatcher.UIThread.RunJobs();
    }

    private sealed class MemoryStore : IIssueflowTokenStore
    {
        public string? Token;
        public string? Read() => Token;
        public void Write(string token) => Token = token;
        public void Delete() => Token = null;
    }

    private sealed class FakeGitHub : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("""{"login":"example"}""") });
        }
    }

    [Fact]
    public void EnterInSettingsTextBoxesKeepsSettingsOpenAndSavesAnEnteredToken() => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var store = new MemoryStore();
        var api = new FakeGitHub();
        using var http = new HttpClient(api);
        var window = new SettingsWindow(new MainViewModel(new AppConfig { CheckForUpdates = false }), new IssueflowCredentials(store, http));
        try
        {
            window.Show();
            window.ShowGeneral(SettingsWindow.GeneralSectionFor("issueflow")!.Value);
            Dispatcher.UIThread.RunJobs();
            var token = window.IssueflowToken;
            token.Focus();
            Press(window);
            Assert.True(window.IsVisible);
            Assert.Equal(0, api.Requests);
            token.Text = "github_pat_mock";
            Dispatcher.UIThread.RunJobs();
            Press(window);
            Assert.True(window.IsVisible);
            Assert.Equal(1, api.Requests);
            Assert.Equal("github_pat_mock", store.Token);

            // A box without an Enter handler of its own.
            var other = new TextBox();
            ((Panel)token.Parent!).Children.Add(other);
            Dispatcher.UIThread.RunJobs();
            other.Focus();
            Press(window);
            Assert.True(window.IsVisible);
        }
        finally { if (window.IsVisible) window.Close(); }
    });

    [Fact]
    public void EnterInASubtabNameBoxSavesWithoutStartingButStartStillTakesEnter() => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var vm = new MainViewModel(new AppConfig
        {
            CheckForUpdates = false,
            Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas", Enabled = true, SubTabs = [new() { Name = "Atlas-api", Enabled = true }] }],
        });
        // Counts starts and never finishes one: no shell or terminal is run.
        var starts = 0;
        vm.RunStartWork = _ => { starts++; return new TaskCompletionSource<MainViewModel.StartOutcome>().Task; };
        var window = new MainWindow(vm) { Width = 1100, Height = 720 };
        try
        {
            window.Show();
            Dispatcher.UIThread.RunJobs();
            var box = window.GetVisualDescendants().OfType<TextBox>().Single(b => b.IsEffectivelyVisible && b.Text == "Atlas-api");
            box.Focus();
            box.Text = "Atlas-web";
            Press(window);
            Assert.False(box.IsFocused);
            Assert.Equal(0, starts);
            Assert.Equal("Atlas-web", ConfigStore.TryRead()!.Tabs[0].SubTabs[0].Name);

            var start = window.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "LaunchButton");
            start.Focus();
            Press(window);
            Assert.Equal(1, starts);
        }
        finally { window.Close(); }
    });

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EnterInTheInstallQuestionCancelsUnlessInstallWasTabbedTo(bool tabToInstall) => UiSession.Run(() =>
    {
        Loc.Use("sv");
        var vm = new MainViewModel(new AppConfig { CheckForUpdates = false, Tabs = [new() { Name = "Atlas", Directory = "/srv/atlas" }] });
        var owner = new Window();
        owner.Show();
        try
        {
            var dialog = new ConfirmInstallWindow(vm.Tabs[0]);
            var answer = dialog.ShowDialog<bool>(owner);
            Dispatcher.UIThread.RunJobs();
            var cancel = dialog.FindControl<Button>("CancelInstall")!;
            Assert.True(cancel.IsFocused);
            Assert.True(cancel.IsDefault);
            if (tabToInstall) Press(dialog, Key.Tab, PhysicalKey.Tab);
            Press(dialog);
            Assert.False(dialog.IsVisible);
            Assert.True(answer.IsCompleted);
            Assert.Equal(tabToInstall, answer.Result);
        }
        finally { owner.Close(); }
    });
}
