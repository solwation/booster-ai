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

    private static string PopupJson(string route = "#popup/issue/sample/alpha/7", string title = "\"Sample issue\"",
        string width = "720", string height = "820", string type = "issueflow:popup:1") =>
        $$"""{"type":"{{type}}","route":"{{route}}","title":{{title}},"width":{{width}},"height":{{height}}}""";

    [Fact]
    public void APopupRequestOpensItsRouteOnTheDashboardWithTitleAndSize()
    {
        var popup = IssueflowSession.Popup(Url, Url + "#overview", PopupJson());
        Assert.Equal(new IssueflowPopup(Url + "#popup/issue/sample/alpha/7", "Sample issue", 720, 820), popup);
        // A popup page may open further popups (parent and sub-issues).
        Assert.NotNull(IssueflowSession.Popup(Url + "#popup/issue/sample/alpha/7", Url + "#popup/issue/sample/alpha/7", PopupJson()));
    }

    [Theory]
    [InlineData("#overview")]
    [InlineData("#popup")]
    [InlineData("#popup/")]
    [InlineData("#popup/issue//7")]
    [InlineData("#popup/issue/sample alpha/7")]
    [InlineData("#popup/issue/sample/alpha/7?x=1")]
    [InlineData("#popup/issue/sample/alpha/7#again")]
    [InlineData("popup/issue/sample/alpha/7")]
    [InlineData("https://example.invalid/#popup/issue/sample/alpha/7")]
    [InlineData("#popup/issue/sample\\u0000/7")]
    public void OnlyAPopupHashOnTheDashboardIsARoute(string route) =>
        Assert.Null(IssueflowSession.Popup(Url, Url, PopupJson(route)));

    [Theory]
    [InlineData("\"issueflow:popup:1\"")]
    [InlineData("\"issueflow:ready:1\"")]
    [InlineData("[]")]
    [InlineData("not json")]
    [InlineData("{\"type\":\"issueflow:popup:2\",\"route\":\"#popup/issue/sample/alpha/7\"}")]
    [InlineData("{\"type\":\"issueflow:popup:1\",\"route\":7}")]
    [InlineData("{\"type\":\"issueflow:popup:1\"}")]
    public void OtherMessagesAreNoPopupRequests(string json) => Assert.Null(IssueflowSession.Popup(Url, Url, json));

    [Theory]
    [InlineData("http://solwation.github.io/github-dashboard/")]
    [InlineData("https://solwation.github.io.evil.invalid/github-dashboard/")]
    [InlineData(Url + "?redirect=other")]
    [InlineData("about:blank")]
    public void OnlyTheDashboardMayAskForPopupsOrToClose(string other)
    {
        Assert.Null(IssueflowSession.Popup(other, Url, PopupJson()));
        Assert.Null(IssueflowSession.Popup(Url, other, PopupJson()));
        Assert.False(IssueflowSession.IsClose(other, Url, "\"issueflow:close:1\""));
        Assert.False(IssueflowSession.IsClose(Url, other, "\"issueflow:close:1\""));
        Assert.True(IssueflowSession.IsClose(Url + "#popup/issue/sample/alpha/7", Url + "#popup/issue/sample/alpha/7", "\"issueflow:close:1\""));
        Assert.False(IssueflowSession.IsClose(Url, Url, "\"issueflow:close:2\""));
    }

    [Theory]
    [InlineData("\"  Line\\nbreak\\u0007 \"", "Linebreak")]
    [InlineData("\"\"", "Issueflow")]
    [InlineData("null", "Issueflow")]
    [InlineData("42", "Issueflow")]
    public void TheTitleIsPlainText(string title, string expected) =>
        Assert.Equal(expected, IssueflowSession.Popup(Url, Url, PopupJson(title: title))!.Title);

    [Fact]
    public void ALongTitleIsShortened() =>
        Assert.Equal(IssueflowSession.PopupTitleLength,
            IssueflowSession.Popup(Url, Url, PopupJson(title: $"\"{new string('x', 500)}\""))!.Title.Length);

    [Theory]
    [InlineData("100", "100000", IssueflowSession.PopupMinWidth, IssueflowSession.PopupMaxHeight)]
    [InlineData("0", "-5", IssueflowSession.PopupWidth, IssueflowSession.PopupHeight)]
    [InlineData("\"720\"", "null", IssueflowSession.PopupWidth, IssueflowSession.PopupHeight)]
    [InlineData("1e400", "500.5", IssueflowSession.PopupWidth, 500.5)]
    public void TheSizeIsClampedOrDefaulted(string width, string height, double expectedWidth, double expectedHeight)
    {
        var popup = IssueflowSession.Popup(Url, Url, PopupJson(width: width, height: height))!;
        Assert.Equal((expectedWidth, expectedHeight), (popup.Width, popup.Height));
    }

    [Fact]
    public void TheHostSaysItOpensPopupWindows() =>
        Assert.Contains("Object.freeze({ version: 1, popups: 1 })", IssueflowSession.IdentifyHost);

    [Fact]
    public void ThePopupWindowFollowsThePageZoomWithinTheScreen()
    {
        Assert.Equal(new Avalonia.Size(900, 1025), IssueflowPopupWindow.FitSize(720, 820, 1.25, null));
        Assert.Equal(new Avalonia.Size(900, 720), IssueflowPopupWindow.FitSize(720, 820, 1.25, new Avalonia.Size(1920, 800)));
        Assert.Equal(new Avalonia.Size(720, 820), IssueflowPopupWindow.FitSize(720, 820, double.NaN, new Avalonia.Size(0, 0)));
    }

    [Fact]
    public void ThePopupWindowOpensCentredOverThePaneWithinTheScreen()
    {
        var area = new Avalonia.PixelRect(0, 0, 1920, 1040);
        // A pane in the right half (or in a detached window there): centred over it.
        Assert.Equal(new Avalonia.PixelPoint(1080, 210),
            IssueflowPopupWindow.CenterOver(new Avalonia.PixelRect(960, 0, 960, 1040), new Avalonia.PixelSize(720, 620), area));
        // A small pane near the right edge: the popup stays on the screen.
        Assert.Equal(new Avalonia.PixelPoint(1200, 0),
            IssueflowPopupWindow.CenterOver(new Avalonia.PixelRect(1700, -50, 200, 100), new Avalonia.PixelSize(720, 620), area));
        // A second screen to the left: its own working area.
        Assert.Equal(new Avalonia.PixelPoint(-1500, 100),
            IssueflowPopupWindow.CenterOver(new Avalonia.PixelRect(-1600, 0, 900, 900), new Avalonia.PixelSize(700, 700),
                new Avalonia.PixelRect(-1920, 0, 1920, 1080)));
        // Larger than the screen: the top-left corner stays visible.
        Assert.Equal(new Avalonia.PixelPoint(0, 0),
            IssueflowPopupWindow.CenterOver(new Avalonia.PixelRect(0, 0, 400, 400), new Avalonia.PixelSize(2500, 1200), area));
    }
}
