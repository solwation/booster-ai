namespace BoosterAI;

/// <summary>A loaded Issueflow page that can move between native parent windows without reloading (#759).</summary>
internal interface IIssueflowPage<in THost>
{
    /// <summary>Shows the page in <paramref name="parent"/>, the native child window of <paramref name="host"/>.</summary>
    void Show(THost host, nint parent);

    /// <summary>Hides the page in the hidden parking window; it keeps its document, scroll position and sign-in. A page not started yet loads there.</summary>
    void Park();

    /// <summary>Ends the page and its browser.</summary>
    void Close();

    /// <summary>
    /// #773: hides the shown page in its host while BoosterAI draws over the pane (a pane drag's frame, or a popup, #781), or shows it again. The page keeps
    /// its document; a native window would otherwise cover what is drawn there. The next <see cref="Show"/> or <see cref="Park"/> uncovers it.
    /// </summary>
    void Cover(bool covered);
}

/// <summary>
/// #759: keeps one page alive while no host shows it. A host attaches its native window (a pane's child HWND) and detaches it when
/// the window goes away; the page then waits parked instead of closing, so the next host shows the same document at once. Only the
/// last attached host shows the page: a pane moving to another place may attach its new window before the old one is destroyed.
/// The page closes only on <see cref="Close"/> (token changed or removed, app exit) or when it fails.
/// </summary>
internal sealed class IssueflowKeeper<THost>(Func<IssueflowKeeper<THost>, IIssueflowPage<THost>> create) where THost : class
{
    private IIssueflowPage<THost>? _page;
    private Action? _failed;

    /// <summary>The host showing the page, or null while it is parked or closed.</summary>
    internal THost? Host { get; private set; }

    internal IIssueflowPage<THost>? Page => _page;
    internal bool HasPage => _page is not null;

    /// <summary>Shows the page in <paramref name="parent"/>, creating it first if none is kept. <paramref name="failed"/> runs if it fails while shown there.</summary>
    internal void Attach(THost host, nint parent, Action failed)
    {
        Host = host;
        _failed = failed;
        _page ??= create(this);
        _page.Show(host, parent);
    }

    /// <summary>#766: loads the page parked, before any host shows it, so its notifications come from the start. Nothing when a page is kept.</summary>
    internal void Preload()
    {
        if (_page is not null) return;
        _page = create(this);
        _page.Park();
    }

    /// <summary>Parks the page when <paramref name="host"/> still shows it; a host that another one replaced changes nothing.</summary>
    internal void Detach(THost host)
    {
        if (!ReferenceEquals(Host, host)) return;
        Host = null;
        _failed = null;
        _page?.Park();
    }

    /// <summary>#773, #781: covers or uncovers the page while <paramref name="host"/> shows it; a host that another one replaced changes nothing.</summary>
    internal void Cover(THost host, bool covered)
    {
        if (ReferenceEquals(Host, host)) _page?.Cover(covered);
    }

    /// <summary>The page reports that it can no longer be shown: close it and let its host offer a retry.</summary>
    internal void Fail(IIssueflowPage<THost> page)
    {
        if (!ReferenceEquals(page, _page)) return;
        var failed = _failed;
        Close();
        failed?.Invoke();
    }

    /// <summary>Closes the kept page; the next <see cref="Attach"/> creates a new one.</summary>
    internal void Close()
    {
        var page = _page;
        _page = null;
        Host = null;
        _failed = null;
        page?.Close();
    }
}
