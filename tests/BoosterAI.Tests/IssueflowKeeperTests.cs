using BoosterAI;
using Xunit;

namespace BoosterAI.Tests;

/// <summary>#759: the Issueflow pane's page survives its pane's window and closes only when told to or when it fails.</summary>
public sealed class IssueflowKeeperTests
{
    private sealed class FakePage : IIssueflowPage<string>
    {
        internal readonly List<string> Calls = [];
        internal int Loads;

        public void Show(string host, nint parent)
        {
            // A real page starts its one navigation on the first show.
            if (Calls.Count == 0) Loads++;
            Calls.Add($"show {host} {parent}");
        }

        public void Park() => Calls.Add("park");
        public void Close() => Calls.Add("close");
        public void Cover(bool covered) => Calls.Add(covered ? "cover" : "uncover");
    }

    private readonly List<FakePage> _pages = [];
    private readonly IssueflowKeeper<string> _keeper;
    private int _failures;

    public IssueflowKeeperTests() => _keeper = new(_ =>
    {
        var page = new FakePage();
        _pages.Add(page);
        return page;
    });

    private void Attach(string host, nint parent) => _keeper.Attach(host, parent, () => _failures++);

    [Fact]
    public void LeavingAndComingBackKeepsTheSamePageWithoutReloading()
    {
        Attach("pane 1", 10);
        _keeper.Detach("pane 1");
        Attach("pane 1", 11);
        _keeper.Detach("pane 1");
        Attach("pane 3", 12);

        var page = Assert.Single(_pages);
        Assert.Equal(1, page.Loads);
        Assert.Equal(["show pane 1 10", "park", "show pane 1 11", "park", "show pane 3 12"], page.Calls);
        Assert.Equal("pane 3", _keeper.Host);
    }

    /// <summary>#773: a pane drag hides the page in the host that shows it; an old host's drag changes nothing.</summary>
    [Fact]
    public void OnlyTheShowingHostCoversThePage()
    {
        Attach("pane 1", 10);
        _keeper.Cover("pane 1", true);
        Attach("pane 2", 11);
        _keeper.Cover("pane 1", false);
        _keeper.Cover("pane 2", true);
        _keeper.Cover("pane 2", false);
        _keeper.Detach("pane 2");
        _keeper.Cover("pane 2", true);
        Assert.Equal(["show pane 1 10", "cover", "show pane 2 11", "cover", "uncover", "park"], Assert.Single(_pages).Calls);
    }

    [Fact]
    public void PreloadStartsOnePageParkedAndThePaneTakesItOver()
    {
        _keeper.Preload();
        _keeper.Preload();
        Attach("pane", 10);
        _keeper.Preload();
        Assert.Equal(["park", "show pane 10"], Assert.Single(_pages).Calls);
        Assert.Equal("pane", _keeper.Host);
    }

    [Fact]
    public void AMoveThatAttachesTheNewPaneFirstKeepsItShown()
    {
        Attach("old", 10);
        Attach("new", 20);
        _keeper.Detach("old");

        var page = Assert.Single(_pages);
        Assert.Equal(["show old 10", "show new 20"], page.Calls);
        Assert.Equal("new", _keeper.Host);
    }

    [Fact]
    public void CloseEndsTheKeptPageAndTheNextPaneStartsANewOne()
    {
        Attach("pane", 10);
        _keeper.Detach("pane");
        _keeper.Close();
        Assert.False(_keeper.HasPage);
        Assert.Equal(["show pane 10", "park", "close"], _pages[0].Calls);

        Attach("pane", 11);
        Assert.Equal(2, _pages.Count);
        Assert.Equal(["show pane 11"], _pages[1].Calls);
    }

    [Fact]
    public void CloseWhileShownClosesOnceAndALateDetachChangesNothing()
    {
        Attach("pane", 10);
        _keeper.Close();
        _keeper.Detach("pane");
        _keeper.Close();

        Assert.Equal(["show pane 10", "close"], Assert.Single(_pages).Calls);
        Assert.Null(_keeper.Host);
    }

    [Fact]
    public void AFailedPageClosesAndOffersItsHostARetry()
    {
        Attach("pane", 10);
        _keeper.Fail(_pages[0]);

        Assert.Equal(1, _failures);
        Assert.Equal(["show pane 10", "close"], _pages[0].Calls);
        Assert.False(_keeper.HasPage);
    }

    [Fact]
    public void AParkedPageThatFailsClosesWithoutTellingAnyPane()
    {
        Attach("pane", 10);
        _keeper.Detach("pane");
        _keeper.Fail(_pages[0]);

        Assert.Equal(0, _failures);
        Assert.Equal(["show pane 10", "park", "close"], _pages[0].Calls);
    }

    [Fact]
    public void AnOldPageFailingLateChangesNothing()
    {
        Attach("pane", 10);
        var old = _pages[0];
        _keeper.Close();
        Attach("pane", 11);
        _keeper.Fail(old);

        Assert.Equal(0, _failures);
        Assert.True(_keeper.HasPage);
        Assert.Equal(["show pane 11"], _pages[1].Calls);
    }
}
