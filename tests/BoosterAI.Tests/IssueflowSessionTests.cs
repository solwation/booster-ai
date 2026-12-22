using System.Text.Json;
using Xunit;

namespace BoosterAI.Tests;

public class IssueflowSessionTests
{
    private const string Url = IssueflowSession.Dashboard;
    private const string Ready = "\"issueflow:ready:1\"";

    [Theory]
    [InlineData("http://solwation.github.io/github-dashboard/")]
    [InlineData("https://solwation.github.io.evil.invalid/github-dashboard/")]
    [InlineData("https://solwation.github.io@evil.invalid/github-dashboard/")]
    [InlineData("https://solwation.github.io/other/")]
    [InlineData(Url + "?redirect=other")]
    [InlineData(Url + "index.html")]
    [InlineData("about:blank")]
    public void NeitherAnotherSenderNorAnotherCurrentDocumentGetsTheToken(string other)
    {
        var session = new IssueflowSession();
        session.BeginNavigation();
        Assert.False(IssueflowSession.IsDashboard(other));
        Assert.Null(session.Reply(other, Url, Ready, "example"));
        Assert.Null(session.Reply(Url, other, Ready, "example"));
    }

    [Fact]
    public void OnlyOneReplyPerDocumentAndOnlyWithValidatedCredentials()
    {
        var session = new IssueflowSession();
        Assert.Null(session.Reply(Url, Url, Ready, "example"));
        session.BeginNavigation();
        Assert.Null(session.Reply(Url, Url, Ready, null));
        Assert.Null(session.Reply(Url, Url, "\"issueflow:ready:2\"", "example"));
        using var message = JsonDocument.Parse(session.Reply(Url, Url + "#overview", Ready, "example")!);
        Assert.Equal("boosterai:session:1", message.RootElement.GetProperty("type").GetString());
        Assert.Equal("example", message.RootElement.GetProperty("token").GetString());
        Assert.Null(session.Reply(Url, Url, Ready, "example"));
        session.BeginNavigation();
        Assert.NotNull(session.Reply(Url, Url, Ready, "replacement"));
    }
}
