using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Threading;

namespace BoosterAI;

/// <summary>Keeps each session window's tabs in row order (#254); see <see cref="TerminalOrder"/>.</summary>
public sealed partial class MainViewModel
{
    private DispatcherTimer? _arrangeTimer;
    private bool _arrangeReturnFocus;
    private readonly List<string> _arrangeLaunched = [];

    /// <summary>The rows whose terminal tab lives in <paramref name="session"/>'s window, in row order.</summary>
    internal List<TabViewModel> LiveRows(TabSession session) =>
        Tabs.Where(t => t.CanShowTerminalState && t.Session?.WindowName == session.WindowName && t.TrackId is not null).ToList();

    // A session can contain both windowless and Windows Terminal tabs after a settings change.
    private List<TabViewModel> WindowRows(TabSession session) => LiveRows(session).Where(t => t.Track?.Headless != true).ToList();

    /// <summary>The window as BoosterAI believes it to be (own ids, null for a foreign tab), from the saved order.</summary>
    internal List<string?> BelievedWindow(TabSession session) =>
        TerminalOrder.Believed(session.WindowOrder, WindowRows(session).Select(t => t.TrackId!));

    /// <summary>The titles a row's terminal tab may show: a renamed tab shows its launch name until the status poll retitles it (#281), then its current name.</summary>
    private static IReadOnlyList<string> TitlesOf(TabViewModel row) =>
        new[] { row.Name, row.LaunchedAs?.Name ?? row.Name }.Select(TerminalOrder.Title).Distinct().ToList();

    /// <summary>What locating <paramref name="tab"/>'s terminal tab needs (#336), or null when it has none to locate.</summary>
    internal TerminalFocus.Request? FocusRequest(TabViewModel tab)
    {
        if (tab.Track?.Headless == true || tab.Session is not { } session || tab.TrackId is not { } id) return null;
        var rows = WindowRows(session);
        var believed = BelievedWindow(session);
        // Own tabs in BoosterAI's last known order, so equal titles are matched as they were last seen (#254).
        var own = believed.OfType<string>().Concat(rows.Select(r => r.TrackId!)).Distinct()
            .SelectMany(i => rows.FirstOrDefault(r => r.TrackId == i) is { } row ? TitlesOf(row).Select(t => (i, t)) : [])
            .ToList();
        return new(session.WindowName, id, own, session.WindowOrder, rows.Select(r => r.TrackId!).ToList());
    }

    /// <summary>
    /// Shows <paramref name="tab"/>'s terminal tab (#253, #336): takes a fresh snapshot of the window off the UI thread
    /// (after any arrange in progress, so it sees the tabs where that put them), focuses the tab at its real index, and keeps
    /// what it saw as the saved order. When the position is not certain nothing is focused; the status line says why and the
    /// row's status popup opens with the explanation (<see cref="TerminalNotFound"/>, #341).
    /// False when the tab has nothing to show on this platform.
    /// </summary>
    internal bool ShowTerminalTab(TabViewModel tab)
    {
        // Windows Terminal stays hidden (#368): never raise it; the embedded terminal view takes the click instead (#367).
        if ((TerminalsHidden || tab.Track?.Headless == true) && TerminalHider.Supported) { OpenEmbeddedTerminal(tab); return true; }
        if (!TerminalFocus.Windows || tab.Session is not { } session || FocusRequest(tab) is not { } request) return false;
        var name = tab.Name.Trim();
        var previous = ArrangeTask;
        var ui = Dispatcher.UIThread.CheckAccess() && SynchronizationContext.Current is not null
            ? TaskScheduler.FromCurrentSynchronizationContext() : TaskScheduler.Default;
        ArrangeTask = ShowTask = previous.ContinueWith(_ =>
            {
                var resolution = TerminalFocus.Resolve(request, TerminalOrder.Read, windows: true);
                if (resolution.Command is { } command) TerminalFocus.Run(command);
                return resolution;
            }, TaskScheduler.Default)
            .ContinueWith(t =>
            {
                // A read or run that failed unexpectedly did nothing either, so it gets the same explanation (#343).
                if (t.IsCompletedSuccessfully)
                {
                    if (t.Result.Seen is { } seen) session.WindowOrder = seen;
                    if (t.Result.Command is not null) { tab.ShowTerminalProblem = null; return; }
                }
                ShowStatus(Loc.Format("tab.show.unknown", name));
                // The status line alone is easily missed after a click that did nothing (#341): the row's popup says why.
                tab.ShowTerminalProblem = Loc.Format("tab.show.unknown.peek", name);
                TerminalNotFound?.Invoke(tab);
            }, ui);
        return true;
    }

    /// <summary>Show in terminal could not locate the tab for certain (#341); the window opens the row's status popup.</summary>
    internal event Action<TabViewModel>? TerminalNotFound;

    /// <summary>The latest Show in terminal; tests wait for it.</summary>
    internal Task ShowTask { get; private set; } = Task.CompletedTask;

    /// <summary>After a launch into <paramref name="session"/>'s window: the new tabs were appended at its end.</summary>
    private void TabsAppended(TabSession session, IReadOnlyList<string> before, IReadOnlyList<string> launched)
    {
        if (launched.Count == 0) return;
        var slots = TerminalOrder.Believed(session.WindowOrder, before);
        slots.AddRange(launched.Where(id => !slots.Contains(id)));
        session.WindowOrder = slots;
        // A fresh window got its tabs in row order already; only tabs added to a window with tabs may be out of place.
        if (before.Count > 0) ScheduleArrange(reorder: false, launched);
    }

    /// <summary>
    /// Arranges the windows a moment after the last request, so Alt+Up pressed several times, or the tabs of one launch,
    /// cause one terminal command. A reorder gives the focus back to BoosterAI afterwards.
    /// </summary>
    internal void ScheduleArrange(bool reorder, IReadOnlyList<string>? launched = null)
    {
        if (!TerminalOrder.Supported || Screenshot.Active) return;
        _arrangeReturnFocus |= reorder;
        if (launched is not null) _arrangeLaunched.AddRange(launched);
        _arrangeTimer ??= new DispatcherTimer(TimeSpan.FromSeconds(1), DispatcherPriority.Background, (_, _) => { _arrangeTimer!.Stop(); ArrangeNow(); });
        _arrangeTimer.Stop();
        // New tabs need a moment before Windows Terminal shows them.
        _arrangeTimer.Interval = TimeSpan.FromMilliseconds(_arrangeLaunched.Count > 0 ? 1500 : 800);
        _arrangeTimer.Start();
    }

    /// <summary>A completed arrange; tests wait for it.</summary>
    internal Task ArrangeTask { get; private set; } = Task.CompletedTask;

    internal void ArrangeNow()
    {
        var returnFocus = _arrangeReturnFocus;
        var launched = _arrangeLaunched.ToList();
        _arrangeReturnFocus = false;
        _arrangeLaunched.Clear();
        var main = (Avalonia.Application.Current?.ApplicationLifetime as IClassicDesktopStyleApplicationLifetime)?.MainWindow;
        var giveBack = returnFocus && main is { IsActive: true };
        var work = new List<(TabSession Session, Func<TerminalOrder.Outcome> Run)>();
        foreach (var session in Tabs.Select(t => t.Session).OfType<TabSession>().DistinctBy(s => s.WindowName).ToList())
        {
            var rows = WindowRows(session);
            if (rows.Count < 2) continue;
            var believed = BelievedWindow(session);
            var desired = rows.Select(r => r.TrackId!).ToList();
            var titles = rows.ToDictionary(r => r.TrackId!, TitlesOf);
            var fresh = launched.Where(desired.Contains).ToList();
            var window = session.WindowName;
            var directory = session.Directory;
            work.Add((session, () => TerminalOrder.ArrangeWindow(window, believed, desired, titles, fresh, fresh.FirstOrDefault(), Thread.Sleep,
                line => TerminalOrder.Log(directory, line))));
        }
        if (work.Count == 0) return;
        KeepTerminalsHidden(); // every Windows Terminal command brings its window forward, also a hidden one (#384)
        var previous = ArrangeTask;
        ArrangeTask = previous.ContinueWith(_ => work.Select(w => (w.Session, Outcome: w.Run())).ToList(), TaskScheduler.Default)
            .ContinueWith(t =>
            {
                if (!t.IsCompletedSuccessfully) return;
                foreach (var (session, outcome) in t.Result)
                    if (outcome.Slots is { } slots) session.WindowOrder = slots;
                // Windows Terminal brings its window forward for every command; a reorder in BoosterAI should not leave it there.
                if (giveBack && t.Result.Any(r => r.Outcome.Ran) && main is not null)
                    DispatcherTimer.RunOnce(() => main.Activate(), TimeSpan.FromMilliseconds(400));
            }, Dispatcher.UIThread.CheckAccess() && SynchronizationContext.Current is not null
                ? TaskScheduler.FromCurrentSynchronizationContext() : TaskScheduler.Default);
    }
}
