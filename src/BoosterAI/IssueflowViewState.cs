namespace BoosterAI;

/// <summary>
/// #746: what the Issueflow view looked like (zoom, dashboard page), kept in <see cref="AppConfig"/> so a new view opens as the last
/// one was left: after the terminal view went back to the main page, a layout change or a restart. Each Issueflow pane's browser reads
/// it when it starts and writes back what the user changes.
/// </summary>
internal sealed class IssueflowViewState(AppConfig config, Action save)
{
    /// <summary>The app's state; a fresh in-memory one until <see cref="App"/> connects it to config.json (screenshots and tests).</summary>
    internal static IssueflowViewState Current { get; set; } = new(new AppConfig(), () => { });

    /// <summary>WebView2's own zoom limits.</summary>
    internal const double MinZoom = 0.25, MaxZoom = 5;

    internal static double NormalizeZoom(double zoom) =>
        double.IsFinite(zoom) && zoom > 0 ? Math.Clamp(zoom, MinZoom, MaxZoom) : 1;

    internal double Zoom => NormalizeZoom(config.IssueflowZoom);

    /// <summary>The address to open: the remembered dashboard page when it is still a dashboard address, else the dashboard's start.</summary>
    internal string StartUrl => IssueflowSession.IsDashboard(config.IssueflowPage) ? config.IssueflowPage : IssueflowSession.Dashboard;

    internal void RememberZoom(double zoom)
    {
        if (!double.IsFinite(zoom) || zoom <= 0) return;
        var normalized = NormalizeZoom(zoom);
        if (Math.Abs(normalized - config.IssueflowZoom) < 0.001) return;
        config.IssueflowZoom = normalized;
        save();
    }

    /// <summary>Keeps <paramref name="url"/> when it is a dashboard address; any other page (never shown, see IsDashboard) is ignored.</summary>
    internal void RememberPage(string? url)
    {
        if (url is null || !IssueflowSession.IsDashboard(url) || url == config.IssueflowPage) return;
        config.IssueflowPage = url;
        save();
    }

    internal bool Maximized
    {
        get => config.IssueflowMaximized;
        set
        {
            if (config.IssueflowMaximized == value) return;
            config.IssueflowMaximized = value;
            save();
        }
    }
}
