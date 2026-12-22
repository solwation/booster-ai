using System.ComponentModel;
using System.Net;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

[Collection(ConfigFileCollection.Name)]
public class IssueflowCredentialsTests
{
    private const string Sample = "github_pat_mock";

    private sealed class MemoryStore : IIssueflowTokenStore
    {
        public string? Token;
        public bool Fail;
        public string? Read() => Fail ? throw new Win32Exception(5) : Token;
        public void Write(string token) => Token = Fail ? throw new Win32Exception(5) : token;
        public void Delete() => Token = Fail ? throw new Win32Exception(5) : null;
    }

    private sealed class FakeGitHub : HttpMessageHandler
    {
        public HttpStatusCode Code = HttpStatusCode.OK;
        public string Response = """{"login":"example"}""";
        public List<string?> Seen { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal("https://api.github.com/user", request.RequestUri?.AbsoluteUri);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.NotEmpty(request.Headers.UserAgent);
            Seen.Add(request.Headers.Authorization?.Parameter);
            return Task.FromResult(new HttpResponseMessage(Code) { Content = new StringContent(Response) });
        }
    }

    [Fact]
    public async Task OnlySuccessfulValidationAndStorageEnableThePane()
    {
        var store = new MemoryStore();
        var api = new FakeGitHub();
        using var http = new HttpClient(api);
        var credentials = new IssueflowCredentials(store, http);
        var events = new List<string?>();
        credentials.Changed += () => events.Add(credentials.ValidatedToken);
        await credentials.InitializeAsync();
        await credentials.CheckAsync("bad\nheader");
        Assert.Empty(api.Seen);
        await credentials.CheckAsync(" " + Sample + " ");
        Assert.Equal([Sample], api.Seen);
        Assert.Equal(Sample, store.Token);
        Assert.True(credentials.IsValidated);
        api.Code = HttpStatusCode.Unauthorized;
        await credentials.CheckAsync("ghp_invalid");
        Assert.Equal(IssueflowStatus.Invalid, credentials.Status);
        Assert.Equal(Sample, store.Token);
        Assert.Equal(Sample, credentials.ValidatedToken);
        api.Code = HttpStatusCode.OK;
        await credentials.CheckAsync("ghp_replacement");
        credentials.Remove();
        Assert.Null(store.Token);
        Assert.Null(credentials.ValidatedToken);
        Assert.False(credentials.HasSavedToken);
        Assert.Equal([Sample, "ghp_replacement", null], events);
    }

    [Theory]
    [InlineData(401, "{}")]
    [InlineData(403, "{}")]
    [InlineData(302, "{}")]
    [InlineData(200, "<html>proxy</html>")]
    [InlineData(200, "{}")]
    public async Task StartupDoesNotTrustSavedCredentialsUntilGitHubConfirmsThem(int code, string response)
    {
        var store = new MemoryStore { Token = Sample };
        var api = new FakeGitHub { Code = (HttpStatusCode)code, Response = response };
        using var http = new HttpClient(api);
        var credentials = new IssueflowCredentials(store, http);
        await credentials.InitializeAsync();
        Assert.Equal([Sample], api.Seen);
        Assert.False(credentials.IsValidated);
        Assert.True(credentials.HasSavedToken);
        api.Code = HttpStatusCode.OK;
        api.Response = """{"login":"sample"}""";
        await credentials.InitializeAsync();
        Assert.True(credentials.IsValidated);
    }

    [Fact]
    public async Task StorageErrorsNeverReportAnUnsavedTokenAsSavedOrDeleted()
    {
        var store = new MemoryStore { Fail = true };
        using var http = new HttpClient(new FakeGitHub());
        var credentials = new IssueflowCredentials(store, http);
        await credentials.InitializeAsync();
        Assert.Equal(IssueflowStatus.StorageError, credentials.Status);
        await credentials.CheckAsync(Sample);
        Assert.False(credentials.IsValidated);
        Assert.Equal(IssueflowStatus.StorageError, credentials.Status);
        store.Fail = false;
        await credentials.CheckAsync(Sample);
        store.Fail = true;
        credentials.Remove();
        Assert.Equal(IssueflowStatus.StorageError, credentials.Status);
        Assert.Equal(Sample, credentials.ValidatedToken);
        Assert.Equal(Sample, store.Token);
    }

    [Fact]
    public void TheFieldIsMaskedAndClearedAndNoSecretReachesConfig() => UiSession.Run(() =>
    {
        var root = Directory.CreateTempSubdirectory("bs-issueflow-").FullName;
        var path = Path.Combine(root, "config.json");
        ConfigStore.UseFile(path);
        var store = new MemoryStore();
        using var http = new HttpClient(new FakeGitHub());
        var credentials = new IssueflowCredentials(store, http);
        var window = new SettingsWindow(new MainViewModel(new AppConfig { CheckForUpdates = false }), credentials);
        try
        {
            window.Show();
            window.ShowGeneral(SettingsWindow.GeneralSectionFor("issueflow")!.Value);
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.IssueflowToken.IsEffectivelyVisible);
            Assert.NotEqual('\0', window.IssueflowToken.PasswordChar);
            Assert.False(window.IssueflowToken.IsUndoEnabled);
            Assert.False(window.IssueflowSave.IsEnabled);
            window.IssueflowToken.Text = Sample;
            Dispatcher.UIThread.RunJobs();
            Assert.True(window.IssueflowSave.IsEnabled);
            window.IssueflowSave.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(Sample, store.Token);
            Assert.True(string.IsNullOrEmpty(window.IssueflowToken.Text));
            Assert.DoesNotContain(Sample, window.IssueflowState.Text!);
            Assert.True(window.IssueflowRemove.IsVisible);
            window.IssueflowRemove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.False(credentials.IsValidated);
            window.IssueflowToken.Text = "ghp_unsaved";
            window.Close();
            var json = File.ReadAllText(path);
            Assert.DoesNotContain(Sample, json);
            Assert.DoesNotContain("ghp_unsaved", json);
        }
        finally
        {
            if (window.IsVisible) window.Close();
            TestFolder.Delete(root);
        }
    });
}
