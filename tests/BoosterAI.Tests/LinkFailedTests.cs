using Avalonia.Controls;
using Avalonia.Threading;
using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#750: a link button whose browser cannot be opened shows the address as selectable text.</summary>
[Collection(ConfigFileCollection.Name)]
public sealed class LinkFailedTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "bs-linkfailed-" + Guid.NewGuid().ToString("N"));
    private readonly string _language = Loc.Language;

    public LinkFailedTests()
    {
        Directory.CreateDirectory(_root);
        ConfigStore.UseFile(Path.Combine(_root, "config.json"));
    }

    public void Dispose()
    {
        Loc.Use(_language);
        TestFolder.Delete(_root);
    }

    [Theory]
    [InlineData("sv", "Länken kunde inte öppnas")]
    [InlineData("en", "The link could not be opened")]
    public void AFailedOpenShowsTheAddressAndASuccessfulOneShowsNothing(string language, string title)
    {
        const string url = "https://example.com/docs#part";
        var (opened, succeeded, shownTitle, address, owned) = UiSession.Run(() =>
        {
            Loc.Use(language);
            var owner = new Window();
            var button = new Button();
            owner.Content = button;
            owner.Show();
            try
            {
                var asked = new List<string>();
                var none = LinkFailedWindow.OpenLink(button, url, u => { asked.Add(u); return true; });
                var shown = LinkFailedWindow.OpenLink(button, url, _ => false)!;
                Dispatcher.UIThread.RunJobs();
                var result = (asked.Single(), none is null, shown.Title,
                    shown.FindControl<SelectableTextBlock>("UrlText")!.Text, ReferenceEquals(shown.Owner, owner));
                shown.Close();
                return result;
            }
            finally { owner.Close(); }
        });
        Assert.Equal(url, opened);
        Assert.True(succeeded);
        Assert.Equal(title, shownTitle);
        Assert.Equal(url, address);
        Assert.True(owned);
    }
}
