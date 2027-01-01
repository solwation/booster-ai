using System.Globalization;
using System.Diagnostics;

namespace BoosterAI;

/// <summary>
/// The embedded terminal view of one tab (#367): plays the tab's mirror (#366) into a <see cref="TerminalEmulator"/> and sends keys,
/// pastes and, while BoosterAI hides the WSL windows (#368), the view's own size to the CLI. <see cref="Poll"/> (the view's timer, about
/// 30 times a second) attaches and follows the mirror:
/// <list type="bullet">
/// <item>The mirror file still holds the CLI's output from its start (base 0, under 1 MiB): it is replayed, so the screen and the
/// scrollback are exact, and the view goes on from its end.</item>
/// <item>Older output was cut away: the emulator starts empty, the view asks the CLI to redraw (a one-column size bump) and plays from
/// the offset bs_pty names for that redraw; after <see cref="RedrawWait"/> without an answer it plays what the file holds.</item>
/// <item>A gap (the file was cut back past the view, or a new CLI started) starts over the same way.</item>
/// </list>
/// While attached it checks the log once a second and at every new stream. A brief gap keeps the last frame visible. A confirmed
/// exit drops the mirror, and a new stream gets the held size again.
/// The emulator always has the CLI's size from the mirror's header. Not thread-safe: the UI thread drives it.
/// </summary>
public sealed class TerminalViewModel : Observable, IDisposable
{
    /// <summary>The local paths Ctrl+click opens (#792); null: only web links.</summary>
    internal TerminalPaths? Paths { get; set; }

    public static readonly TimeSpan RedrawWait = TimeSpan.FromSeconds(3);
    /// <summary>How often the view writes an "alive" line, so bs_pty keeps looking for keys every 0.02 s (it slows down after 30 s).</summary>
    public static readonly TimeSpan KeepAliveEvery = TimeSpan.FromSeconds(20);
    /// <summary>For this long after a key or a paste the view polls faster (<see cref="Typing"/>), so the echo shows soon (#385).</summary>
    public static readonly TimeSpan TypingWindow = TimeSpan.FromSeconds(1);
    /// <summary>How often the view looks for a mirror normally vs while a tab is starting or restarting (#412).</summary>
    public static readonly TimeSpan LookInterval = TimeSpan.FromSeconds(1);
    public static readonly TimeSpan FastLookInterval = TimeSpan.FromMilliseconds(200);
    /// <summary>Brief grace after startup/restart finishes while bs_pty writes its first mirror header, so NoMirror never flashes (#412).</summary>
    public static readonly TimeSpan StartGrace = TimeSpan.FromSeconds(4);
    /// <summary>How long to keep a frame while retrying an established terminal's unavailable log, screen or shell.</summary>
    public static readonly TimeSpan MirrorRecoveryGrace = TimeSpan.FromSeconds(4);
    /// <summary>
    /// At most this much output is played per poll. A view's timer also gives each poll a time (<see cref="PlayBudget"/>, #502),
    /// which ends it much sooner; this bounds a poll without one (tests, and a caller outside a timer).
    /// </summary>
    public const int MaxPerPoll = 512 * 1024;

    // What one read takes from the mirror: one buffer per thread (the UI thread's, in the app), used by every model in turn.
    [ThreadStatic] private static byte[]? _piece;

    /// <summary>The last poll stopped at its budget with output left to play: whoever drives the model polls again soon.</summary>
    public bool Behind { get; private set; }

    private readonly record struct MirrorObservation(TabMirror? Mirror, TabLog? Log, bool HasLogSource);

    private readonly Func<MirrorObservation> _open;
    private readonly Func<long> _now;
    private TabMirror? _mirror;
    private MirrorPosition? _at;
    private string? _redraw;
    private long _redrawSince, _lastAlive, _lastLook, _lastInput;
    private (TabSession? Session, string? Id) _track;
    private string? _stream, _restartStream;
    private int _latestGeneration, _streamGeneration, _endedGeneration = -1;
    private bool _wasTabLoading, _wasRestarting, _graceRestarting, _startupComplete, _waitingForHeader;
    private long? _graceUntil, _mirrorMissingSince;
    private string? _sampleLoading;
    // _wantSize: the cells that fit the view, kept even before a mirror is attached; _sentSize: what the current CLI was sent.
    private (int Cols, int Rows)? _wantSize, _sentSize;
    private bool _ownsSize, _disposed;
    private readonly Func<string?> _pasteFolder;
    private long _noticeSince;

    /// <param name="open">The tab's mirror, or null when it has none (<see cref="TabSession.Mirror"/>); asked again once a second and at a new stream.</param>
    /// <param name="clock">Milliseconds on a monotonic clock (tests replace it).</param>
    /// <param name="pasteFolder">Where pasted images are saved for an agent that takes their path (<see cref="ClipboardPaste.Folder"/>); null: none.</param>
    /// <param name="scrollback">Lines the emulator keeps above the screen (a row's hover preview, #429, keeps none).</param>
    public TerminalViewModel(TabViewModel? tab, Func<TabMirror?> open, Func<long>? clock = null, Func<string?>? pasteFolder = null,
        int scrollback = TerminalEmulator.DefaultScrollback)
        : this(tab, () => new MirrorObservation(open(), null, false), clock, pasteFolder, scrollback) { }

    private TerminalViewModel(TabViewModel? tab, Func<MirrorObservation> open, Func<long>? clock, Func<string?>? pasteFolder, int scrollback)
    {
        Tab = tab;
        _track = CurrentTrack;
        Emulator = new TerminalEmulator(scrollback: scrollback);
        if (tab is not null) tab.PropertyChanged += OnTabChanged;
        _open = open;
        _pasteFolder = pasteFolder ?? (() => tab?.Session is { } session && tab.TrackId is { } id ? ClipboardPaste.Folder(session.Directory, id) : null);
        _now = clock ?? (() => Stopwatch.GetTimestamp() * 1000 / Stopwatch.Frequency);
        _lastLook = _lastInput = long.MinValue / 2;
        _wasTabLoading = IsTabStartingOrRestarting;
        _wasRestarting = IsRestarting;
    }

    /// <summary>The view of <paramref name="tab"/>'s mirror in its current session.</summary>
    public static TerminalViewModel For(TabViewModel tab, Func<long>? clock = null) =>
        new(tab, () => ObserveMirror(tab), clock, null, TerminalEmulator.DefaultScrollback);

    /// <summary>
    /// A read-only follower of <paramref name="tab"/>'s mirror for the row's hover preview (#429): no scrollback, and it never sets the
    /// CLI's size (<see cref="OwnsSize"/> stays off) or types; like any late view it may ask for one redraw when the file was cut.
    /// </summary>
    public static TerminalViewModel Preview(TabViewModel tab) =>
        new(tab, () => ObserveMirror(tab), null, null, scrollback: 0);

    private static MirrorObservation ObserveMirror(TabViewModel tab)
    {
        if (tab.Session is not { } session || tab.TrackId is not { } id) return default;
        var (mirror, log) = session.ReadMirror(id);
        return new(mirror, log, true);
    }

    private (TabSession? Session, string? Id) CurrentTrack => (Tab?.Session, Tab?.TrackId);

    /// <summary>How long an ended shell's poll waits for the relay's exit code before it reports the end without one.</summary>
    private static readonly TimeSpan EndedExitWait = TimeSpan.FromMilliseconds(250);

    internal PaneShell? Shell { get; private init; }
    private PaneShellSession? _shellSession;
    public bool IsShell => Shell.HasValue;
    internal string? ShellStartError { get; set; }
    internal bool ShellStarted => ShellStartError is null && (_sample || _shellSession is { Ended: false });

    internal static TerminalViewModel ForShell(PaneShell shell, string distro, bool sample = false)
    {
        var model = new TerminalViewModel(null, () => null) { Shell = shell, _ownsSize = true, IsLive = true, _sample = sample };
        if (sample)
        {
            model.Emulator.Feed(shell is PaneShell.Bash or PaneShell.WSL ? "demo@workstation:~$ pwd\r\n/home/demo\r\ndemo@workstation:~$ " : @"C:\Users\Demo>");
            return model;
        }
        try
        {
            model._shellSession = PaneShellSession.Start(shell, distro);
            model.Emulator.Reply += reply => model._shellSession?.Send(reply);
        }
        catch (Exception e) when (e is IOException or System.ComponentModel.Win32Exception or InvalidOperationException or NotSupportedException or UnauthorizedAccessException)
        {
            model.ShellStartError = e.Message;
            model.Emulator.Feed(Loc.Format("terminal.shell.failure", shell, e.Message));
        }
        return model;
    }

    /// <summary>The user has typed in this shell, so stepping past it keeps it (#543).</summary>
    internal bool ShellUsed { get; private set; }

    public TabViewModel? Tab { get; }
    public TerminalEmulator Emulator { get; }

    public PaneStatistics? Statistics { get; private init; }
    public bool IsStatistics => Statistics is not null;
    internal static TerminalViewModel ForStatistics(MainViewModel owner, bool sample) =>
        new(null, () => null, scrollback: 0) { Statistics = owner.OpenPaneStatistics(sample) };

    internal const string IssueflowTitle = "Issueflow.";
    public bool IsIssueflow { get; private init; }
    internal WebpageState? Webpage { get; private init; }
    public bool IsWebpage => Webpage is not null;
    internal bool IsUtility => IsStatistics || IsIssueflow || IsWebpage;
    internal static TerminalViewModel ForWebpage(MainViewModel vm) =>
        new(null, () => null, scrollback: 0) { Webpage = vm.Webpage };
    internal static TerminalViewModel ForIssueflow() =>
        new(null, () => null, scrollback: 0) { IsIssueflow = true };

    public string Title => IsWebpage ? Loc.Get("terminal.pane.webpage") : IsIssueflow ? IssueflowTitle : IsStatistics ? Loc.Get("terminal.pane.statistics") : IsShell ? Loc.Get("terminal.pane.shell") : Tab?.Name.Trim() ?? "";
    public string AgentText => Tab is null ? "" : Loc.Display("llm", Tab.Llm);

    /// <summary>The agent's name beside its icon in the header (#392); the same word as the main window's Agent list.</summary>
    public string AgentName => AgentText;
    /// <summary>The tab's model (and non-standard effort, #594) as the main window holds it; empty without a model choice (#392).</summary>
    public string ModelText => ModelOf(Tab?.Llm, Tab?.Model, Tab?.Effort);
    public bool HasModel => ModelText.Length > 0;
    /// <summary>"claude · opus" or "claude · opus · high", or just "claude" without a model: no dangling separator (#392, #594).</summary>
    public string AgentModelText => AgentModel(Tab?.Llm, Tab?.Model, AccountText, Tab?.Effort);

    /// <summary>
    /// The tab's account beside the agent (#397), the label of the main window's Agent box (<see cref="AgentChoice.AccountName"/>, shown when the
    /// agent has several accounts); empty with a single account, so no label and no empty parentheses.
    /// </summary>
    public string AccountText => Tab?.SelectedAgentChoice is { ShowAccount: true, AccountName: { Length: > 0 } name } ? name : "";
    public bool HasAccountText => AccountText.Length > 0;
    public string? AccountTip => Tab?.SelectedAgentChoice is { ShowAccount: true } choice ? choice.Tip : null;

    /// <summary>The model (and non-standard effort, #594) to show: none for a shell tab or a blank model.</summary>
    internal static string ModelOf(string? llm, string? model, string? effort = null)
    {
        if (llm is null || llm == Catalog.ShellOnly || string.IsNullOrWhiteSpace(model)) return "";
        var text = model.Trim();
        var eff = Catalog.DisplayEffort(llm, effort);
        return eff.Length > 0 ? text + " · " + eff : text;
    }

    /// <summary>The agent's name, then " · " and the model (and non-standard effort) when there is one.</summary>
    internal static string AgentModel(string? llm, string? model, string? account = null, string? effort = null)
    {
        if (llm is null) return "";
        var agent = string.IsNullOrEmpty(account) ? Loc.Display("llm", llm) : Loc.Format("agent.account.name", Loc.Display("llm", llm), account);
        return ModelOf(llm, model, effort) is { Length: > 0 } m ? agent + " · " + m : agent;
    }

    /// <summary>Raised when the tab's <see cref="TabViewModel.Track"/> changes (e.g. after a restart or start in a pane).</summary>
    internal event Action? TrackChanged;

    private void OnTabChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(TabViewModel.Track)) { SyncTrack(); TrackChanged?.Invoke(); return; }
        if (e.PropertyName == nameof(TabViewModel.PendingContext)) { RefreshContext(); return; }
        if (e.PropertyName is nameof(TabViewModel.Restarting) or nameof(TabViewModel.IsStarting) or nameof(TabViewModel.IsRunning))
        {
            SyncTabLoading();
            RefreshContext();
            return;
        }
        if (e.PropertyName is not (nameof(TabViewModel.Llm) or nameof(TabViewModel.Model) or nameof(TabViewModel.Effort) or nameof(TabViewModel.Account) or nameof(TabViewModel.SelectedAgentChoice) or nameof(TabViewModel.AccountLabel))) return;
        foreach (var n in new[] { nameof(AgentText), nameof(AgentName), nameof(ModelText), nameof(HasModel), nameof(AgentModelText), nameof(AccountText), nameof(HasAccountText), nameof(AccountTip) }) Raise(n);
    }

    private bool IsRestarting => Tab is { Restarting: true } or { RestartQueued: true };
    private bool IsTabStartingOrRestarting => IsRestarting || Tab is { IsStarting: true };
    private bool InStartGrace(long now) => _graceUntil is { } until && now < until;

    private void SyncTabLoading()
    {
        var nowRestarting = IsRestarting;
        var wasRestarting = _wasRestarting;
        _wasRestarting = nowRestarting;
        if (nowRestarting && !wasRestarting && !_sample)
        {
            _restartStream = _stream;
            _startupComplete = false;
            _mirrorMissingSince = null;
            _lastLook = long.MinValue / 2;
            Drop();
        }
        var nowLoading = !_startupComplete && IsTabStartingOrRestarting;
        if (nowLoading)
        {
            _wasTabLoading = true;
            _graceUntil = null;
            _graceRestarting = false;
        }
        else if (_wasTabLoading)
        {
            _wasTabLoading = false;
            if (Tab is { IsTerminalFailure: true })
            {
                _graceUntil = null;
                _graceRestarting = false;
            }
            else if (!HasMirror)
            {
                _graceUntil = _now() + (long)StartGrace.TotalMilliseconds;
                _graceRestarting = wasRestarting;
                _lastLook = long.MinValue / 2;
            }
        }
        else if (Tab is { IsTerminalFailure: true })
        {
            _graceUntil = null;
            _graceRestarting = false;
        }
        RaiseLoadingState();
    }

    private void SyncTrack()
    {
        var track = CurrentTrack;
        if (_track == track) return;
        _track = track;
        _stream = _restartStream = null;
        _latestGeneration = _streamGeneration = 0;
        _endedGeneration = -1;
        _startupComplete = _looked = false;
        _graceUntil = _mirrorMissingSince = null;
        _lastLook = long.MinValue / 2;
        Drop();
    }

    private void RaiseLoadingState()
    {
        foreach (var n in new[] { nameof(ShowTerminal), nameof(IsTabLoading), nameof(IsLoading), nameof(LoadingText), nameof(NoMirror), nameof(IsWaiting) })
            Raise(n);
    }

    /// <summary>Why the tab cannot receive context commands. Each button also checks whether the running agent has its command.</summary>
    public ContextCommand.Block ContextBlock { get; private set; } = ContextCommand.Block.Unsupported;
    public bool CanSendContext => ContextBlock == ContextCommand.Block.None;
    private string? ContextAgentName => _sample ? Tab?.Llm : Tab?.LaunchedAs?.Llm;
    private string? InterpreterGeneration => _sample ? "standalone" : Tab?.InputLog?.InterpreterGeneration;
    private string? CommandFor(string kind) => ContextCommand.CommandFor(ContextAgentName, kind, InterpreterGeneration);
    /// <summary>The button of <paramref name="kind"/> can be clicked: the tab takes commands and its agent has that one (#422).</summary>
    private bool Can(string kind) => CanSendContext && CommandFor(kind) is not null;
    public bool CanClear => Can(ContextCommand.ClearKind);
    public bool CanCompact => Can(ContextCommand.CompactKind);
    /// <summary>The tab is idle as its row shows it (Ledig): a click sends at once (Rensa after its confirmation) instead of asking.</summary>
    public bool ContextIdle { get; private set; }

    /// <summary>The kind ("clear" or "compact") waiting for the tab to become idle (#398), or null.</summary>
    public string? WaitingKind => CanSendContext ? Tab?.PendingContext?.Kind : null;
    public bool ClearWaiting => WaitingKind == ContextCommand.ClearKind;
    public bool CompactWaiting => WaitingKind == ContextCommand.CompactKind;
    /// <summary>The halves' labels: "Rensa", or "Rensar när ledig …" while it waits (#398).</summary>
    public string ClearText => Loc.Get(ClearWaiting ? "terminal.clear.waiting" : "terminal.clear");
    public string CompactText => Loc.Get(CompactWaiting ? "terminal.compact.waiting" : "terminal.compact");
    public string ClearTip => Tip(ContextCommand.ClearKind);
    public string CompactTip => Tip(ContextCommand.CompactKind);
    /// <summary>A context command waits (#433): the ⋮ More actions button is tinted and says which.</summary>
    public bool HasContextWaiting => WaitingKind is not null;
    /// <summary>The ⋮ button's tooltip (#433): "More actions", plus the waiting command's label while one waits.</summary>
    public string MoreTip => WaitingKind is null ? Loc.Get("terminal.more") : Loc.Get("terminal.more") + "\n" + (ClearWaiting ? ClearText : CompactText);
    /// <summary>The ⋮ menu's Stäng av (#433): its accessible name names the tab, "Stäng av Atlas".</summary>
    public string TurnOffName => Loc.Format("terminal.turnoff.name", Tab?.Name.Trim() ?? "");
    /// <summary>The ⋮ button's help text for screen readers (#433): the waiting command's label, else empty.</summary>
    public string MoreHelp => WaitingKind is null ? "" : ClearWaiting ? ClearText : CompactText;

    private string Tip(string kind)
    {
        if (!CanSendContext) return Loc.Get(ContextCommand.BlockKey(ContextBlock));
        if (CommandFor(kind) is not { } command) return Loc.Format("terminal." + kind + ".missing", Loc.Display("llm", ContextAgentName ?? ""));
        return WaitingKind == kind ? Loc.Format("terminal." + kind + ".waiting.tip", command)
            : Loc.Format("terminal." + kind + ".tip", command) + (ContextIdle ? "" : "\n" + Loc.Get("terminal.ctx.busy.tip"));
    }

    /// <summary>Looks at the tab again (the view's timer); the buttons follow it.</summary>
    public void RefreshContext()
    {
        var block = _sample ? (ContextCommand.Supports(ContextAgentName) && !StartCommands.RunsOnce(Tab?.ToConfig(forLaunch: true))
            ? ContextCommand.Block.None : ContextCommand.Block.Unsupported)
            : Tab?.ContextBlock ?? ContextCommand.Block.Unsupported;
        var idle = Tab?.ContextIdle ?? false;
        var waiting = Tab?.PendingContext;
        var profile = (ContextAgentName, InterpreterGeneration);
        if (block == ContextBlock && idle == ContextIdle && waiting == _shownWaiting && profile == _shownProfile) return;
        ContextBlock = block;
        ContextIdle = idle;
        _shownWaiting = waiting;
        _shownProfile = profile;
        foreach (var n in new[] { nameof(ContextBlock), nameof(CanSendContext), nameof(CanClear), nameof(CanCompact), nameof(ContextIdle), nameof(WaitingKind), nameof(ClearWaiting),
            nameof(CompactWaiting), nameof(ClearText), nameof(CompactText), nameof(ClearTip), nameof(CompactTip), nameof(HasContextWaiting), nameof(MoreTip), nameof(MoreHelp) }) Raise(n);
    }
    private PendingContextCommand? _shownWaiting;
    private (string? Name, string? InterpreterGeneration) _shownProfile;

    /// <summary>What a click on Rensa or Sammanfatta does (#398).</summary>
    public enum ContextClick { Blocked, Sent, Ask, Cancelled }

    /// <summary>
    /// A click on the half of <paramref name="kind"/>: a wait of that kind is cancelled; on an idle tab Sammanfatta is sent at once;
    /// otherwise the view asks (<see cref="Question"/>, then <see cref="Answer"/>). Blocked: nothing can be typed now.
    /// </summary>
    public ContextClick Click(string kind)
    {
        RefreshContext();
        if (!Can(kind) || Tab is null) return ContextClick.Blocked;
        if (WaitingKind == kind)
        {
            Tab.PendingContext = null;
            RefreshContext();
            return ContextClick.Cancelled;
        }
        if (ContextCommand.Asks(kind, ContextIdle)) return ContextClick.Ask;
        return Send(kind, interrupt: false) ? ContextClick.Sent : ContextClick.Blocked;
    }

    /// <summary>
    /// The question a click asks: on an idle tab Rensa's confirmation (Avbryt, Rensa); on a busy one what the tab does now and the
    /// choice of waiting until it is idle, interrupting it now or cancelling, with Rensa's warning in the same text.
    /// </summary>
    public string Question(string kind)
    {
        if (ContextIdle) return Loc.Get("terminal.clear.confirm");
        var now = Tab switch
        {
            { AwaitingApproval: true } => "terminal.ctx.now.approval",
            { PendingRestart: true } => "terminal.ctx.now.restart",
            _ => "terminal.ctx.now.working",
        };
        return Loc.Get(now) + " " + Loc.Get("terminal." + kind + ".ask");
    }

    /// <summary>The answer to <see cref="Question"/>: false when nothing was sent or queued.</summary>
    public bool Answer(string kind, ContextCommand.Choice choice)
    {
        RefreshContext();
        if (!Can(kind) || Tab is null || choice == ContextCommand.Choice.Cancel) return false;
        if (choice == ContextCommand.Choice.Now || ContextIdle) return Send(kind, interrupt: choice == ContextCommand.Choice.Now && !ContextIdle);
        Tab.QueueContextCommand(kind);
        RefreshContext();
        return true;
    }

    private bool Send(string kind, bool interrupt)
    {
        var sent = Tab!.SendContextCommand(kind, interrupt);
        if (sent) Sent();
        RefreshContext();
        return sent;
    }

    /// <summary>The tab has a mirror the view follows (false: an older tab-lib.sh, no bs_pty, or no CLI running).</summary>
    public bool HasMirror => _mirror is not null || _sample || IsShell;
    private bool _sample;

    /// <summary>
    /// For screenshots (#367, #412): the invented <see cref="TerminalSample"/> screen shown as a live tab, (<paramref name="noMirror"/>)
    /// the message of a tab without a mirror, or (<paramref name="loading"/>) the BoosterAI startup/restart loading splash. Nothing is read or written.
    /// </summary>
    internal static TerminalViewModel Sample(TabViewModel tab, bool noMirror, byte[]? recording = null, int sampleVariant = 0, int cols = TerminalSample.Cols, string? loading = null)
    {
        var model = new TerminalViewModel(tab, () => null);
        if (loading is not null || (!noMirror && (tab.Restarting || tab.IsStarting)))
        {
            model._sampleLoading = loading ?? (tab.Restarting ? "restarting" : "starting");
            return model;
        }
        if (noMirror)
        {
            model._looked = true;
            return model;
        }
        model._sample = true;
        model.RefreshContext();
        model.Emulator.Resize(cols, TerminalSample.Rows);
        if (recording is not null) model.Emulator.Feed(recording);
        else model.Emulator.Feed(TerminalSample.ScreenForPane(tab, sampleVariant, cols));
        model.IsLive = true;
        return model;
    }
    /// <summary>The tab is starting up, restarting or in the brief handoff grace before its new mirror opens (#412).</summary>
    public bool IsTabLoading => _sampleLoading is not null || (!_sample && !_startupComplete && (IsTabStartingOrRestarting || InStartGrace(_now())));
    /// <summary>True when the terminal canvas itself should be visible (hidden while starting or restarting so the splash takes over, #412).</summary>
    public bool ShowTerminal => IsLive && !IsTabLoading;
    /// <summary>True when the BoosterAI logo splash and loading message should show instead of the canvas or error (#412).</summary>
    public bool IsLoading => IsTabLoading || IsWaiting;
    /// <summary>The status message under the BoosterAI logo while the tab starts, restarts, updates or fetches its screen (#412).</summary>
    public string LoadingText =>
        _sampleLoading == "restarting" || Tab is { Restarting: true } or { RestartQueued: true } || (_graceUntil is not null && _graceRestarting)
            ? UpdatingText() ?? Loc.Get("terminal.loading.restarting")
        : _sampleLoading == "updating" ? UpdatingText(SampleUpdateElapsed)!
        : UpdatingText() is { } updating ? updating
        : _sampleLoading == "starting" || Tab is { IsStarting: true } || _graceUntil is not null
            ? Loc.Get("terminal.loading.starting")
        : Loc.Get("terminal.waiting");
    /// <summary>The invented time the updating splash of a screenshot shows (--fake-terminal-view updating).</summary>
    private static readonly TimeSpan SampleUpdateElapsed = TimeSpan.FromSeconds(67);

    /// <summary>
    /// "Updating agent … 1:07 – at most 7 min" while the tab's shell updates its CLI (#586): the time it has taken, so a slow
    /// download is told from a hang, and the limit after which the installed version starts anyway. Null: no update runs.
    /// </summary>
    private string? UpdatingText(TimeSpan? sample = null) =>
        (sample ?? Tab?.UpdateElapsed(DateTime.UtcNow)) is { } elapsed
            ? Loc.Format("terminal.loading.updating", FormatElapsed(elapsed), (int)Math.Ceiling(TabStatus.UpdateDeadline.TotalMinutes))
            : null;

    internal static string FormatElapsed(TimeSpan elapsed) =>
        ((int)elapsed.TotalMinutes).ToString(CultureInfo.InvariantCulture) + ":" + elapsed.Seconds.ToString("00", CultureInfo.InvariantCulture);

    private string? _shownLoadingText;

    /// <summary>The view looked and the tab has no mirror (suppressed while starting/restarting so the error never flashes, #412).</summary>
    public bool NoMirror => _looked && !HasMirror && !IsLoading;
    private bool _looked;

    /// <summary>Attached and showing the CLI's screen (false while it waits for the first redraw).</summary>
    public bool IsLive
    {
        get => _live;
        private set
        {
            if (!Set(ref _live, value)) return;
            Raise(nameof(IsWaiting));
            Raise(nameof(IsLoading));
            Raise(nameof(LoadingText));
        }
    }
    private bool _live;

    /// <summary>The tab has a mirror but the view has not shown its screen yet.</summary>
    public bool IsWaiting => _waitingForHeader || HasMirror && !IsLive;

    /// <summary>
    /// The view sets the CLI's size (BoosterAI hides the WSL windows, so the view is the only surface): <see cref="ViewSize"/> sends it.
    /// Turning it off gives the CLI the tab terminal's own size back.
    /// </summary>
    public bool OwnsSize
    {
        get => _ownsSize;
        set
        {
            if (_ownsSize == value) return;
            _ownsSize = value;
            if (!value) Release();
            else SendSize();
            Raise();
        }
    }

    /// <summary>
    /// The cells that fit the view; sent to the CLI while <see cref="OwnsSize"/> (and only when they changed). Kept when no mirror is
    /// attached yet (the view measures itself before the first poll), and sent once one is, and again to a new CLI.
    /// </summary>
    public void ViewSize(int cols, int rows)
    {
        if (cols < 1 || rows < 1) return;
        _wantSize = (cols, rows);
        SendSize();
    }

    private void SendSize()
    {
        if (!_ownsSize || _wantSize is not { } size || _sentSize == size) return;
        if (IsShell)
        {
            _sentSize = size;
            var cols = Math.Min(size.Cols, 4000);
            var rows = Math.Min(size.Rows, 1000);
            Emulator.Resize(cols, rows);
            _shellSession?.Resize(cols, rows);
            return;
        }
        if (WritableMirror is not { } mirror) return;
        _sentSize = size;
        mirror.SetSize(Math.Min(size.Cols, 4000), Math.Min(size.Rows, 1000));
    }

    private void Release()
    {
        if (_sentSize is null) return;
        _sentSize = null;
        if (_track == CurrentTrack) _mirror?.ReleaseSize();
    }

    private TabMirror? WritableMirror =>
        _mirrorMissingSince is null && _track == CurrentTrack && !_disposed && Tab is not { WindowClosed: true } ? _mirror : null;

    /// <summary>Keys for the CLI (already encoded, <see cref="TerminalInput"/>).</summary>
    public void Send(string keys)
    {
        if (keys.Length == 0) return;
        if (IsShell)
        {
            ShellUsed = true;
            if (_shellSession?.Send(keys) == true) Sent();
            return;
        }
        if (!IsLive || WritableMirror is not { } mirror) return;
        // The keys are written to the tab's control file on this thread (#612: named in the responsiveness log if that is slow).
        using (UiActivity.Enter("terminal-input")) mirror.SendText(keys);
        Sent();
        // Enter (or Ctrl+Enter told apart, #528) sends what was typed: a question AI monitoring flagged is answered (#707).
        if (keys is TerminalKeys.Enter or "\u001b[13;5u") Tab?.AnsweredByUser();
    }

    /// <summary>Pasted text, bracketed when the CLI turned bracketed paste on (mode 2004).</summary>
    public void Paste(string text)
    {
        if (text.Length > 0) Send(TabMirror.PasteText(text, Emulator.BracketedPaste));
    }

    /// <summary>How the tab's agent takes a clipboard image (#396).</summary>
    public ImagePaste ImageMethod => ClipboardPaste.For(Tab?.Llm);

    /// <summary>
    /// The clipboard holds an image and no text (#396): <see cref="ImagePaste.Key"/> sends the agent's paste key, so it reads the image
    /// itself; <see cref="ImagePaste.Path"/> saves it with <paramref name="writePng"/> (null: it could not be read) and pastes the
    /// file's path as the agent's shell sees it. An agent without images gets nothing and <see cref="PasteNotice"/> says why, as does a
    /// failed save. True when something was sent.
    /// </summary>
    public bool PasteImage(Action<Stream>? writePng)
    {
        if (!IsLive || WritableMirror is null) return false;
        switch (ImageMethod)
        {
            case ImagePaste.Key:
                Send(ClipboardPaste.PasteKey);
                return true;
            case ImagePaste.Path:
                if (writePng is null || _pasteFolder() is not { } folder || ClipboardPaste.Save(folder, writePng, DateTime.Now) is not { } path)
                {
                    ShowNotice(Loc.Get("terminal.paste.failed"));
                    return false;
                }
                Paste(ClipboardPaste.PathText(OperatingSystem.IsWindows() ? PathMapping.ToWslPath(path) : path));
                return true;
            default:
                ShowNotice(Loc.Format("terminal.paste.unsupported", AgentName));
                return false;
        }
    }

    /// <summary>How long <see cref="PasteNotice"/> is shown under the terminal (#396).</summary>
    public static readonly TimeSpan NoticeTime = TimeSpan.FromSeconds(8);

    /// <summary>Why a paste sent nothing (#396), shown under the terminal for <see cref="NoticeTime"/>; null: none.</summary>
    public string? PasteNotice { get; private set; }
    public bool HasPasteNotice => PasteNotice is not null;

    /// <summary>Screenshots only (--fake-paste-notice): shows <paramref name="text"/> as a paste notice.</summary>
    internal void ShowSampleNotice(string text) => ShowNotice(text);

    internal void ShowNotice(string? text)
    {
        _noticeSince = _now();
        if (PasteNotice == text) return;
        PasteNotice = text;
        Raise(nameof(PasteNotice));
        Raise(nameof(HasPasteNotice));
    }

    /// <summary>
    /// A key or paste went out within <see cref="TypingWindow"/>: the view polls faster then, since its echo is on the way (#385).
    /// </summary>
    public bool Typing => _now() - _lastInput < TypingWindow.TotalMilliseconds;

    /// <summary>Raised after a key or paste was sent (the view speeds up its timer at once).</summary>
    public event Action? Input;

    private void Sent()
    {
        _lastAlive = _lastInput = _now();
        Input?.Invoke();
    }

    /// <summary>
    /// Follows the mirror; true when the screen changed. With a <paramref name="budget"/> it plays piece by piece while the budget
    /// has time left (always one piece), and goes on from there at the next poll.
    /// </summary>
    public bool Poll(PlayBudget? budget = null)
    {
        Behind = false;
        if (_disposed || _sample) return false;
        if (IsShell)
        {
            if (_shellSession is null) return false;
            var before = Emulator.Version;
            Behind = _shellSession.Poll(Emulator, budget);
            if (_shellSession.Ended)
            {
                _shellSession.Dispose();
                // At EOF the relay is already ending; the exit code is waited for only briefly, never a slow close's full wait (#506).
                var exit = _shellSession.Closed.Wait(EndedExitWait) ? _shellSession.ExitCode : null;
                var shell = Shell.GetValueOrDefault();
                var message = shell is PaneShell.WSL or PaneShell.Bash && exit is not null and not 0
                    ? Loc.Format("terminal.shell.relayFailure", shell, exit.Value)
                    : Loc.Format("terminal.shell.ended", shell);
                _shellSession = null;
                Emulator.Feed("\r\n" + message + "\r\n");
            }
            return Emulator.Version != before;
        }
        SyncTrack();
        var now = _now();
        if (_graceUntil is { } until && now >= until)
        {
            _graceUntil = null;
            _graceRestarting = false;
            RaiseLoadingState();
        }
        if (PasteNotice is not null && now - _noticeSince >= NoticeTime.TotalMilliseconds) ShowNotice(null);
        // The updating splash counts its seconds (#586) without an event of its own.
        if (IsLoading && LoadingText is var text && text != _shownLoadingText)
        {
            _shownLoadingText = text;
            Raise(nameof(LoadingText));
        }
        var version = Emulator.Version;
        var lookEvery = IsLoading || _mirror is not null && _mirrorMissingSince is not null ? FastLookInterval : LookInterval;
        if (now - _lastLook >= lookEvery.TotalMilliseconds)
        {
            if (!Look(now)) return false;
        }
        else if (_mirrorMissingSince is not null) return false;
        if (_mirror is null) return false;
        if (_at is null)
        {
            if (_mirror.ReadHeader() is not { } header) return MirrorMissing(now);
            if (header.Stream != _stream) Look(now);
            else Attach(now, header);
        }
        var played = 0;
        var followedGap = false;
        var piece = _piece ??= new byte[PlayBudget.Piece];
        while (played < MaxPerPoll && _mirror is { } mirror && _at is { } at)
        {
            if (mirror.Read(at, piece, MaxPerPoll - played) is not { } chunk)
            {
                MirrorMissing(now);
                break;
            }
            if (chunk.Gap)
            {
                if (followedGap) break;
                followedGap = true;
                if (chunk.Header.Stream != _stream)
                {
                    if (!Look(now)) break;
                }
                else Attach(now, chunk.Header);
                continue;
            }
            _mirrorMissingSince = null;
            SendSize();
            if (now - _lastAlive >= KeepAliveEvery.TotalMilliseconds)
            {
                _lastAlive = now;
                mirror.KeepAlive();
            }
            Emulator.Resize(chunk.Header.Cols, chunk.Header.Rows);
            if (chunk.Count == 0) break;
            Emulator.Feed(piece.AsSpan(0, chunk.Count));
            played += chunk.Count;
            _at = chunk.Next;
            // A full piece: there may be more. Out of time (or at the poll's limit), it waits for the next poll.
            if (chunk.Count == piece.Length && (played >= MaxPerPoll || budget is { Left: false }))
            {
                Behind = true;
                break;
            }
        }
        return Emulator.Version != version;
    }

    /// <summary>Confirms that the log and screen describe the current CLI before attaching or resuming its mirror.</summary>
    private bool Look(long now)
    {
        _lastLook = now;
        if (!_looked) { _looked = true; Raise(nameof(NoMirror)); }
        var (found, log, hasLogSource) = _open();
        if (Tab is { WindowClosed: true }) return MirrorEnded();
        if (log is not null)
        {
            if (log.CliGeneration < _latestGeneration) return MirrorMissing(now);
            if (log.CliGeneration > _latestGeneration) _mirror?.CancelPending();
            _latestGeneration = log.CliGeneration;
            if (log.Exited || log.CliExit is not null) _endedGeneration = _latestGeneration;
            if (_latestGeneration <= _endedGeneration) return MirrorEnded();
        }
        if (Tab is { IsShellLost: true }) return MirrorMissing(now);
        if (found is null)
        {
            // A missing log or a log read between cli-start and mirror-ready does not confirm that an established CLI stopped.
            return hasLogSource && _stream is not null ? MirrorMissing(now) : MirrorEnded();
        }
        if (found.ReadHeader() is not { } header) return MirrorMissing(now, waitingForHeader: true);
        var sameStream = header.Stream == _stream;
        // The two files can be read on opposite sides of a restart. Wait for the new start and the new stream together.
        if (log is not null && _stream is not null && (log.CliGeneration == _streamGeneration) != sameStream)
            return MirrorMissing(now);
        if ((!_startupComplete && log is not null && Tab?.IsRestartBaseline(log) == true)
            || (header.Stream == _restartStream && (IsRestarting || InStartGrace(now))))
            return MirrorMissing(now);
        if (_mirror is not null && sameStream) return true;

        _mirror?.CancelPending();
        _mirror = found;
        _mirror.BindInputToStream(header.Stream);
        _stream = header.Stream;
        _streamGeneration = _latestGeneration;
        _at = null;
        _redraw = null;
        _sentSize = null;
        _mirrorMissingSince = null;
        _waitingForHeader = false;
        IsLive = false;
        SendSize();
        Attach(now, header);
        Raise(nameof(HasMirror));
        RaiseLoadingState();
        return true;
    }

    private bool MirrorMissing(long now, bool waitingForHeader = false)
    {
        _mirrorMissingSince ??= now;
        if (now - _mirrorMissingSince >= MirrorRecoveryGrace.TotalMilliseconds)
        {
            if (_mirror is not null || _waitingForHeader) Drop();
        }
        else if (waitingForHeader && !_waitingForHeader && _mirror is null)
        {
            _waitingForHeader = true;
            RaiseLoadingState();
        }
        return false;
    }

    private bool MirrorEnded()
    {
        _mirrorMissingSince = null;
        if (_mirror is not null || _waitingForHeader) Drop();
        return false;
    }

    /// <summary>Releases the attachment and its pending controls. Keeps the last stream identity for later observations.</summary>
    private void Drop()
    {
        _mirror?.CancelPending();
        _mirror = null;
        _at = null;
        _redraw = null;
        _sentSize = null;
        _waitingForHeader = false;
        IsLive = false;
        Raise(nameof(HasMirror));
        RaiseLoadingState();
    }

    private void Attach(long now, MirrorHeader header)
    {
        _at = null;
        if (_redraw is not null)
        {
            if (_mirror!.RedrawStart(_redraw) is { } start && start.Stream == header.Stream)
            {
                Start(header, start);
                return;
            }
            if (now - _redrawSince < RedrawWait.TotalMilliseconds) return;
            // No answer: play what the file holds, which is better than nothing.
            Start(header, new MirrorPosition(header.Stream, header.Base));
            return;
        }
        if (header.Base == 0)
        {
            Start(header, new MirrorPosition(header.Stream, 0));
            return;
        }
        // Keep the current frame while this stream draws its replacement.
        _redraw = _mirror!.RequestRedraw();
        _redrawSince = now;
        _lastAlive = now;
    }

    private void Start(MirrorHeader header, MirrorPosition at)
    {
        _redraw = null;
        Emulator.Reset();
        Emulator.Resize(header.Cols, header.Rows);
        _at = at;
        _startupComplete = true;
        _wasTabLoading = false;
        _restartStream = null;
        _graceUntil = null;
        _graceRestarting = false;
        _mirrorMissingSince = null;
        IsLive = true;
        RaiseLoadingState();
    }

    public void Dispose()
    {
        if (_disposed) return;
        if (Tab is not null) Tab.PropertyChanged -= OnTabChanged;
        Release();
        Statistics?.Release();
        _shellSession?.Dispose();
        _shellSession = null;
        // Not disposed: a "size release" that could not be written yet stays with the mirror's retry timer, which stops by itself.
        _mirror?.CloseReader();
        _mirror?.Flush();
        _disposed = true;
    }
}
