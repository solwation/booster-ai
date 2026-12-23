using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#746: the Issueflow view's remembered zoom, page and maximized pane.</summary>
public sealed class IssueflowViewStateTests
{
    [Fact]
    public void RemembersZoomAndDashboardPagesOnlyAndSavesOnChange()
    {
        var config = new AppConfig();
        var saves = 0;
        var state = new IssueflowViewState(config, () => saves++);
        Assert.Equal(1, state.Zoom);
        Assert.Equal(IssueflowSession.Dashboard, state.StartUrl);

        state.RememberZoom(1.5);
        state.RememberZoom(1.5);
        Assert.Equal(1.5, config.IssueflowZoom);
        state.RememberZoom(double.NaN);
        state.RememberZoom(0);
        state.RememberZoom(9);
        Assert.Equal(IssueflowViewState.MaxZoom, state.Zoom);
        Assert.Equal(2, saves);

        state.RememberPage(IssueflowSession.Dashboard + "#repo-12-issue-3");
        Assert.Equal(IssueflowSession.Dashboard + "#repo-12-issue-3", state.StartUrl);
        state.RememberPage("https://example.com/");
        state.RememberPage(IssueflowSession.Dashboard + "?x=1");
        state.RememberPage(null);
        Assert.Equal(IssueflowSession.Dashboard + "#repo-12-issue-3", config.IssueflowPage);
        Assert.Equal(3, saves);

        state.Maximized = true;
        state.Maximized = true;
        Assert.True(config.IssueflowMaximized);
        Assert.Equal(4, saves);
    }

    [Fact]
    public void ReadsOnlySafeValuesFromAnEditedConfig()
    {
        var state = new IssueflowViewState(new AppConfig { IssueflowZoom = -2, IssueflowPage = "https://example.com/#x" }, () => { });
        Assert.Equal(1, state.Zoom);
        Assert.Equal(IssueflowSession.Dashboard, state.StartUrl);
        Assert.Equal(0.25, new IssueflowViewState(new AppConfig { IssueflowZoom = 0.1 }, () => { }).Zoom);
    }
}
