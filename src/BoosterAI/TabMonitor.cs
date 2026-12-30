using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace BoosterAI;

/// <summary>
/// Where a tab writes its status log, as the tab's shell sees the paths (see Launcher.TabScript).
/// Lib is the sourced script, Dir the session directory, Id the tab's file name in it.
/// <paramref name="UpdateClis"/>: the tab updates its AI CLI before starting it (AppConfig.AutoUpdateClis, tab-lib.sh's bs_update).
/// <paramref name="AutoClear"/>: an interactive claude runs under bs_pty so BoosterAI can type /clear into it (AppConfig.AutoClearIdle, #69).
/// <paramref name="Logo"/>: an interactive start or restart first shows BoosterAI's logo (AppConfig.ShowTabLogo, tab-lib.sh's bs_logo, #242).
/// <paramref name="StatusChannel"/>: the tab's agent may report status and questions in tabN.events (AppConfig.TabStatusChannel, TabChannel, #247).
/// <paramref name="Headless"/>: on Linux, whether the tab was started in BoosterAI's windowless PTY host (#566, #576) rather than a terminal window; null on Windows or sessions from before #576.
/// </summary>
public sealed record TabTrack(string Lib, string Dir, string Id, bool UpdateClis = false, bool AutoClear = false, bool Logo = true, bool StatusChannel = false, bool? Headless = null);

public enum TabState { Starting, Running, CliExited, CliMissing, NotStarted, Closed, Lost, Denied }

/// <summary>
/// Whether a running CLI is working on a turn; Unknown for CLIs without hooks (codex, agy). Watching: a one-shot
/// run (bs_stream) finished a turn but its CLI lives on, e.g. claude -p waiting for an orchestra idle watch. Working: hooks
/// or output say idle (or unknown), but the tab's processes use the CPU (#215, TabCpu); never read from the log itself.
/// </summary>
public enum Activity { Unknown, Busy, Idle, Watching, Working }

/// <summary>Where a restart under way stands after a poll (#310).</summary>
public enum RestartProgress { None, Started, Failed, TimedOut }

/// <summary>The status dot's shape in the compact status column (#222).</summary>
public enum StatusDotKind { Plain, Working, Idle, Warn }

/// <summary>
/// What a tab's log says. One line per event, written by tab-lib.sh:
/// "&lt;epoch-ms&gt; start pid=N starttime=N", "… cli-start events=N" (tabN.events' size then, #288), "… cli-exit rc=N", "… exit", and
/// "… denied cli=agy cmd=&lt;base64&gt;" when agy refused a command it could not ask about, and "… busy" /
/// "… idle" / "… waiting" (turn done, background work still running) from claude's hooks, "… approval msg=&lt;base64 hook input&gt;" /
/// "… resumed" (a permission prompt shown / the turn went on, #295), "… next-start" (bs_next took a queued restart, #364),
/// "… update-start cli=X" / "… update-end" (bs_update checks or waits for another tab's update, #364), "… input-ready" / "… input-sent" / "… input-skipped reason=…" / "… input-typed" / "… focus-in" / "… focus-out" / "… mirror-ready protocol=N" / "… mirror-off" from bs_pty, "… turn-done" / "… turn-start" from bs_stream's formatter (a turn ended / output
/// resumed). <paramref name="WatchingSince"/> is the epoch-ms of a turn-done not yet followed by output (null: none).
/// <paramref name="Denied"/> holds those command lines (null: none). An in-place
/// restart logs a new cli-start, which starts the CLI's part of the log over.
/// </summary>
public sealed record TabLog(int? Pid, long? StartTime, bool CliStarted, int? CliExit, bool Exited, IReadOnlyList<string>? Denied = null,
    Activity Activity = Activity.Unknown, long? WatchingSince = null, string? CloseSaveToken = null, bool CanCloseCleanly = false, bool CanRestartExited = false)
{
    /// <summary>Epoch-ms of the last "busy" / "idle" from claude's hooks since the CLI started (null: none).</summary>
    public long? BusyAt { get; init; }
    public long? IdleAt { get; init; }
    /// <summary>True when the latest hook state is "waiting" (Stop fired with active background tasks/crons, #71, #421).</summary>
    public bool IsWaiting { get; init; }
    /// <summary>Epoch-ms of the latest "cli-start" (#310): a restart is over when this differs from what it started from. Null: none.</summary>
    public long? CliStartAt { get; init; }
    /// <summary>Number of CLI starts in this tab's append-only log. Orders mirror observations within a track independently of the clock.</summary>
    internal int CliGeneration { get; init; }
    /// <summary>The Open Interpreter CLI generation reported after cli-start, if detected.</summary>
    public string? InterpreterGeneration { get; init; }
    /// <summary>
    /// Epoch-ms of bs_update's "update-start" not yet followed by "update-end" (#364): the tab checks for, waits for or installs a
    /// CLI update before its CLI starts. A cli-start, cli-exit or the shell's exit also ends it (an update killed outright). Null: none.
    /// </summary>
    public long? UpdatingSince { get; init; }
    /// <summary>
    /// Epoch-ms of bs_next's "next-start" not yet followed by the CLI's start or exit (#364): the shell took a queued restart and runs
    /// its steps before the CLI (reset, logo, update). Null: none.
    /// </summary>
    public long? NextAt { get; init; }
    /// <summary>The CLI runs under tab-lib.sh's bs_pty, which types what BoosterAI writes to tabN.input ("input-ready").</summary>
    public bool InputReady { get; init; }
    /// <summary>Epoch-ms of the last request bs_pty handled ("input-sent" / "input-skipped"); <see cref="InputSent"/>: it was typed.</summary>
    public long? InputAt { get; init; }
    public bool InputSent { get; init; }
    public long? InputReadyAt { get; init; }
    public int InputProtocol { get; init; }
    public long? InputTypedAt { get; init; }
    public string? InputKind { get; init; }
    public long? OrchestraIdleAt { get; init; }
    /// <summary>
    /// Epoch-ms of claude's permission prompt that still waits for the user (#295): an "approval" from the Notification hook
    /// (notification_type permission_prompt) not yet followed by "resumed" (PostToolUse, PostToolUseFailure or PermissionDenied),
    /// a key typed in the tab, the next prompt (busy), the end of the turn (idle, waiting) or a CLI start or exit. Null: none.
    /// </summary>
    public long? ApprovalAt { get; init; }
    /// <summary>What claude says about that prompt ("Claude needs your permission to use Bash"); null when unknown.</summary>
    public string? ApprovalMessage { get; init; }
    /// <summary>
    /// Epoch-ms of bs_pty's latest "focus-in" not followed by "focus-out" (#302): the tab has the terminal's keyboard focus.
    /// Null: it lost the focus, or no focus report came since the CLI started (a CLI that never turns on focus reporting,
    /// ESC [?1004h, or one that does not run under bs_pty); a CLI exit or the tab's exit clears it too.
    /// </summary>
    public long? FocusInAt { get; init; }
    /// <summary>Epoch-ms of bs_pty's latest "focus-out" since the CLI started (#302): the terminal left this tab then. Null: none.</summary>
    public long? FocusOutAt { get; init; }
    /// <summary>
    /// The mirror protocol bs_pty logged ("mirror-ready protocol=N", #366) for the running CLI: it copies the CLI's output to tabN.screen
    /// and takes keys, a size and redraws from tabN.term (<see cref="TabMirror"/>). 0: no mirror (no bs_pty, an older tab-lib.sh,
    /// "mirror-off" after a write error, or the CLI or tab exited).
    /// </summary>
    public int MirrorProtocol { get; init; }
    internal bool NoticeReceipts { get; init; }
    internal string? NoticeToken { get; init; }
    internal string? NoticeResult { get; init; }

    public static TabLog Parse(string text)
    {
        var fold = new TabLogFold();
        foreach (var line in text.Split('\n')) fold.Feed(line);
        return fold.Build();
    }

    /// <summary>The "message" of the Notification hook's input (base64 JSON, #295), on one line and at most 200 characters; null when unreadable.</summary>
    internal static string? ApprovalText(string? base64)
    {
        if (string.IsNullOrEmpty(base64)) return null;
        try
        {
            using var doc = JsonDocument.Parse(Convert.FromBase64String(base64));
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("message", out var m)
                || m.ValueKind != JsonValueKind.String) return null;
            var line = string.Join(' ', m.GetString()!.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
            return line.Length == 0 ? null : line.Length > 200 ? line[..199] + "…" : line;
        }
        catch (Exception e) when (e is FormatException or JsonException) { return null; }
    }

    /// <summary>
    /// Epoch-ms of the latest cli-start in a tab log (null: none). Status channel events before it belong to a CLI that an
    /// in-place restart replaced (#247). Not a TabLog property, so TabLog's equality stays as it was.
    /// </summary>
    public static long? LastCliStart(string text)
    {
        long? last = null;
        foreach (var line in text.Split('\n'))
        {
            var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length >= 2 && parts[1] == "cli-start" && long.TryParse(parts[0], CultureInfo.InvariantCulture, out var at)) last = at;
        }
        return last;
    }

    /// <summary>
    /// The size in bytes of tabN.events when the latest cli-start was logged ("cli-start events=N", #288), or null: no
    /// cli-start, or one from a tab-lib.sh before #288. Events after that offset are the current CLI's, whatever their
    /// wall-clock times say.
    /// </summary>
    public static long? LastCliStartEvents(string text)
    {
        long? last = null;
        foreach (var line in text.Split('\n'))
        {
            var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || parts[1] != "cli-start" || !long.TryParse(parts[0], CultureInfo.InvariantCulture, out _)) continue;
            last = parts.Skip(2).Select(p => p.Split('=', 2)).FirstOrDefault(kv => kv.Length == 2 && kv[0] == "events") is { } kv
                && long.TryParse(kv[1], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
        }
        return last;
    }

    internal static string Decode(string? base64)
    {
        try { return System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(base64 ?? "")); }
        catch (FormatException) { return ""; }
    }

    internal static int? Int(Dictionary<string, string> v, string key) =>
        v.TryGetValue(key, out var s) && int.TryParse(s, CultureInfo.InvariantCulture, out var i) ? i : null;
}

public static class TabStatus
{
    /// <summary>How long a tab may take (WSL boot, login shell) before it counts as not started.</summary>
    public static readonly TimeSpan StartTimeout = TimeSpan.FromSeconds(45);

    /// <summary>tab-lib.sh's bs_update: how long it waits for another tab's update (flock -w) and how long an update may run (bs_up_limit).</summary>
    public const int UpdateLockSeconds = 45, UpdateLimitSeconds = 300;

    /// <summary>
    /// The longest a tab's update-start can honestly stay open (#586): the wait for another tab's update, the update with timeout's
    /// kill grace (bs_up_kill), and a margin for the version and registry checks around it. Past it the tab is no longer shown as
    /// updating; a restart waiting for the update gives up (<see cref="TabViewModel.RestartUpdateLimit"/>).
    /// </summary>
    public static readonly TimeSpan UpdateDeadline = TimeSpan.FromSeconds(UpdateLockSeconds + UpdateLimitSeconds + 60);

    /// <summary>How long terminal output can be quiet before a live CLI without hooks (codex, agy, ...) is shown as idle (#421).</summary>
    public static readonly TimeSpan OutputIdleTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How long terminal output must stay completely silent before a hook-based "busy" without a Stop hook
    /// (e.g. an Esc-interrupted turn or quota error, #421) falls back to idle. Never overrides "waiting" or "approval".
    /// </summary>
    public static readonly TimeSpan BusySilentTimeout = TimeSpan.FromSeconds(90);

    /// <summary>Minimum output silence after an explicit status-channel Done/Idle/Blocked report before treating the tab as idle (#421).</summary>
    public static readonly TimeSpan ChannelIdleSettle = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Refines <paramref name="activity"/> with explicit tab status-channel signals (#421): when no permission prompt waits,
    /// an agent that reported Done/Idle/Blocked (for CLIs without hooks) or Done/Blocked after Stop logged "waiting" (for Claude)
    /// counts as Idle once output has settled and no newer user typing occurred. Run before <see cref="TabCpu.Combine"/> so
    /// active CPU work still produces <see cref="Activity.Working"/>.
    /// </summary>
    public static Activity ApplyChannelIdle(Activity activity, TabLog? log, DateTime? lastOutput, DateTime nowUtc, TabChannelState? channel)
    {
        if (activity != Activity.Busy || log is null || log.ApprovalAt is not null) return activity;
        var status = channel?.Status;
        if (status is null) return activity;
        if (lastOutput is { } last && nowUtc - last < ChannelIdleSettle) return activity;
        if (log.InputTypedAt is { } typed && typed > status.At + 2000) return activity;
        if (log.Activity == Activity.Unknown && status.State is AgentState.Done or AgentState.Idle or AgentState.Blocked
            && (channel!.Open.Count == 0 || status.State == AgentState.Blocked))
            return Activity.Idle;
        if (log.IsWaiting && status.State is AgentState.Done or AgentState.Blocked
            && (log.BusyAt is null || status.At >= log.BusyAt.Value))
            return Activity.Idle;
        return activity;
    }

    /// <summary>
    /// The tab's state from its log (null: no log yet). <paramref name="liveStartTime"/> returns the
    /// start time of a live process with that PID (null: no such process); pass null when liveness
    /// cannot be checked. A PID that is gone or reused while the log has no "exit" means the tab died
    /// without its shell exiting normally (wsl --shutdown, SIGKILL).
    /// </summary>
    public static TabState Evaluate(TabLog? log, TimeSpan sinceLaunch, Func<int, long?>? liveStartTime)
    {
        if (log?.Pid is null) return sinceLaunch < StartTimeout ? TabState.Starting : TabState.NotStarted;
        if (log.Exited) return TabState.Closed;
        if (liveStartTime is not null && liveStartTime(log.Pid.Value) is var live
            && (live is null || (log.StartTime is not null && live != log.StartTime)))
            return TabState.Lost;
        return log.CliExit switch
        {
            null => TabState.Running,
            // No cli-start: the cd failed before the CLI ran.
            _ when !log.CliStarted => TabState.NotStarted,
            126 or 127 => TabState.CliMissing,
            // agy reports success (rc 0) even when it stopped at a denied command.
            _ when log.Denied is not null => TabState.Denied,
            _ => TabState.CliExited,
        };
    }

    /// <summary>Whole minutes since a turn ended (log epoch-ms), for the Watching status; 0 when unknown or in the future.</summary>
    public static long WatchingMinutes(long? sinceMs, DateTime nowUtc) =>
        sinceMs is { } ms ? Math.Max(0, (long)(nowUtc - DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime).TotalMinutes) : 0;

    /// <summary>Whether entering this state deserves a notification; a CLI the user quit (rc 0) does not.</summary>
    public static bool IsUnexpected(TabState state, int? rc) => state switch
    {
        TabState.Starting or TabState.Running => false,
        TabState.CliExited => rc != 0,
        _ => true,
    };

    /// <summary>Field 22 (starttime) of /proc/&lt;pid&gt;/stat; the command name may contain spaces.</summary>
    public static long? ParseProcStartTime(string stat)
    {
        var close = stat.LastIndexOf(')');
        if (close < 0) return null;
        var fields = stat[(close + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // fields[0] is field 3 (state), so field 22 is fields[19].
        return fields.Length > 19 && long.TryParse(fields[19], CultureInfo.InvariantCulture, out var v) ? v : null;
    }
}

/// <summary>
/// <see cref="TabLog.Parse"/> as a fold over the log's lines (#495): feeding the same lines in the same order gives the same
/// <see cref="TabLog"/>, so a log can be parsed once and then only its appended lines. Not thread-safe; the reader locks it.
/// </summary>
internal sealed class TabLogFold
{
    private int? pid, rc;
    private long? start, watching, busyAt, idleAt, inputAt;
    private bool cliStarted, exited, canClose, canRestart, inputReady, inputSent, isWaiting;
    private List<string>? denied;
    private Activity activity = Activity.Unknown;
    private string? closeToken, inputKind;
    private long? inputReadyAt, orchestraIdleAt, inputTypedAt, approvalAt;
    private string? approvalMessage, interpreterGeneration;
    private long? focusInAt, focusOutAt, cliStartAt, updatingSince, nextAt;
    private int inputProtocol, mirrorProtocol, cliGeneration;
    private bool noticeReceipts;
    private string? noticeToken, noticeResult;

    /// <summary>Epoch-ms of the latest cli-start (<see cref="TabLog.LastCliStart"/>).</summary>
    public long? LastCliStart => cliStartAt;
    /// <summary>The events size the latest cli-start logged (<see cref="TabLog.LastCliStartEvents"/>).</summary>
    public long? LastCliStartEvents { get; private set; }

    public TabLogFold Clone()
    {
        var copy = (TabLogFold)MemberwiseClone();
        copy.denied = denied is null ? null : [.. denied];
        return copy;
    }

    public void Feed(string line)
    {
        var parts = line.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // A line still being written (no event yet) is ignored; the next poll reads it whole.
        if (parts.Length < 2 || !long.TryParse(parts[0], CultureInfo.InvariantCulture, out var at)) return;
        var values = parts.Skip(2).Select(p => p.Split('=', 2)).Where(kv => kv.Length == 2)
            .ToDictionary(kv => kv[0], kv => kv[1]);
        switch (parts[1])
        {
            case "start":
                pid = TabLog.Int(values, "pid");
                start = values.TryGetValue("starttime", out var s) && long.TryParse(s, CultureInfo.InvariantCulture, out var st) ? st : null;
                break;
            case "cli-start":
                LastCliStartEvents = values.TryGetValue("events", out var ev)
                    && long.TryParse(ev, NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : null;
                cliGeneration++;
                cliStartAt = at; closeToken = null; cliStarted = true; rc = null; denied = null; activity = Activity.Unknown; watching = null;
                busyAt = idleAt = inputAt = inputReadyAt = orchestraIdleAt = inputTypedAt = null; inputProtocol = 0; inputReady = inputSent = isWaiting = false; inputKind = null;
                approvalAt = null; approvalMessage = null; focusInAt = focusOutAt = null; updatingSince = nextAt = null;
                mirrorProtocol = 0;
                noticeReceipts = false;
                noticeToken = noticeResult = null;
                interpreterGeneration = null;
                break;
            case "interpreter-cli": interpreterGeneration = values.GetValueOrDefault("generation"); break;
            case "update-start": updatingSince = at; break;
            case "update-end": updatingSince = null; break;
            case "next-start": nextAt = at; break;
            case "input-ready": inputReady = true; inputReadyAt = at; inputProtocol = TabLog.Int(values, "protocol") ?? 0; break;
            // A key typed (bs_pty logs the key's own time) once the prompt was reported: the user is at the tab (#295).
            case "input-typed":
                inputTypedAt = at;
                if (at >= approvalAt) approvalAt = null;
                break;
            case "input-sent":
                inputAt = at; inputSent = true; inputKind = values.GetValueOrDefault("kind") ?? "clear";
                if (inputKind == "orkester" && long.TryParse(values.GetValueOrDefault("idle"), out var reloadIdle)) orchestraIdleAt = reloadIdle;
                break;
            case "input-skipped": inputAt = at; inputSent = false; inputKind = values.GetValueOrDefault("kind"); break;
            case "close-ready": canClose = true; break;
            case "restart-ready": canRestart = true; break;
            case "close-save": closeToken = values.GetValueOrDefault("token"); break;
            case "turn-done": watching = at; break;
            case "turn-start": watching = null; break;
            case "busy": activity = Activity.Busy; isWaiting = false; busyAt = at; approvalAt = null; break;
            case "idle": activity = Activity.Idle; isWaiting = false; idleAt = at; approvalAt = null; break;
            // A claude session that started, resumed or was cleared and has run no turn since (#315, #421): idle, not "unknown", so
            // its terminal output (claude redraws on every focus change) does not read as work. No IdleAt: auto-clear and the
            // orchestra reload count from real turns. A start prompt's busy logged first still wins over startup/resume, while /clear
            // (source=clear, or a ready event after "waiting") always resets an interrupted or waiting session back to Idle.
            case "ready":
                if (activity == Activity.Unknown || values.GetValueOrDefault("source") == "clear" || isWaiting)
                {
                    activity = Activity.Idle;
                    isWaiting = false;
                    approvalAt = null;
                }
                break;
            // The turn ended but background work runs on and will start the next one (#71): still working.
            case "waiting": activity = Activity.Busy; isWaiting = true; approvalAt = null; break;
            // A permission prompt waits in the middle of a turn (#295): the tab is not idle, whatever came before.
            case "approval":
                activity = Activity.Busy; isWaiting = false; approvalAt = at; approvalMessage = TabLog.ApprovalText(values.GetValueOrDefault("msg"));
                break;
            case "resumed": approvalAt = null; break;
            // The terminal's focus reports (#302), logged by bs_pty only when the focus changed.
            case "focus-in": focusInAt = at; break;
            case "focus-out": focusInAt = null; focusOutAt = at; break;
            case "mirror-ready":
                mirrorProtocol = TabLog.Int(values, "protocol") ?? 0;
                noticeReceipts = values.GetValueOrDefault("notify") == "1";
                break;
            case "notify-result":
                noticeToken = values.GetValueOrDefault("token");
                noticeResult = values.GetValueOrDefault("result");
                break;
            case "mirror-off": mirrorProtocol = 0; break;
            case "cli-exit": rc = TabLog.Int(values, "rc") ?? -1; inputReady = false; approvalAt = null; focusInAt = null; updatingSince = nextAt = null; mirrorProtocol = 0; break;
            case "exit": exited = true; focusInAt = null; updatingSince = nextAt = null; mirrorProtocol = 0; break;
            case "denied": (denied ??= []).Add(TabLog.Decode(values.GetValueOrDefault("cmd"))); break;
        }
    }

    public TabLog Build() =>
        new(pid, start, cliStarted, rc, exited, denied is null ? null : [.. denied], activity, watching, closeToken, canClose, canRestart)
        {
            BusyAt = busyAt, IdleAt = idleAt, IsWaiting = isWaiting, InputReady = inputReady, InputAt = inputAt, InputSent = inputSent,
            InputReadyAt = inputReadyAt, InputKind = inputKind, OrchestraIdleAt = orchestraIdleAt,
            InputProtocol = inputProtocol, InputTypedAt = inputTypedAt,
            ApprovalAt = approvalAt, ApprovalMessage = approvalAt is null ? null : approvalMessage,
            FocusInAt = focusInAt, FocusOutAt = focusOutAt, CliStartAt = cliStartAt, UpdatingSince = updatingSince, NextAt = nextAt,
            NoticeReceipts = noticeReceipts, NoticeToken = noticeToken, NoticeResult = noticeResult,
            MirrorProtocol = mirrorProtocol, CliGeneration = cliGeneration, InterpreterGeneration = interpreterGeneration,
        };
}

/// <summary>
/// One "Start": a directory with the sourced tab-lib.sh and one log per tab, under
/// %LOCALAPPDATA%\BoosterAI\sessions (Windows, written by WSL via /mnt/c) or
/// ~/.local/share/BoosterAI/sessions (Linux).
/// </summary>
public sealed class TabSession
{
    public static readonly string Lib = """
# BoosterAI tab status log, sourced by the tab's shell: . tab-lib.sh <dir> <tab-id>
bs_dir="$1"
[[ $bs_dir = /* ]] || bs_dir="$PWD/$bs_dir"
bs_id="$2"
bs_log="$1/$2.log"
bs_timing="$1/$2.timing"
# Log times are wall-clock epoch-ms (also a step of it, #280): BoosterAI and the CLI's hooks read and compare them across
# processes (and on Windows across the WSL boundary), which no monotonic clock spans. Intervals use bs_uptime (#280).
# bs_ms: epoch-ms. GNU date has %3N; macOS's BSD date does not (#635), so there perl's Time::HiRes gives it, else whole seconds.
case $(date +%3N 2>/dev/null) in
  [0-9][0-9][0-9]) bs_ms() { date +%s%3N; } ;;
  *) bs_ms() { perl -MTime::HiRes=time -e 'printf q(%d), time*1000' 2>/dev/null || date +%s000; } ;;
esac
bs_ev() { printf '%s %s\n' "$(bs_ms)" "$*" >> "$bs_log" 2>/dev/null; }
bs_input="$1/$2.input"
# The mirror channel (#366): bs_pty copies the CLI's output to tabN.screen and takes keys, a size and redraws from tabN.term.
bs_screen="$1/$2.screen"
bs_term="$1/$2.term"
bs_events="$1/$2.events"
bs_agy_ch_dir=
""" + "\n" + Launcher.ProcShell + """
bs_ev start pid=$$ starttime=$(bs_pstat $$ | cut -d' ' -f22)
# BoosterAI's claude status line (#199) runs python3; without it claude gets the settings without it, keeping the user's own.
command -v python3 >/dev/null 2>&1 || { [ -f "$1/$2.claude-plain.json" ] && cp -f "$1/$2.claude-plain.json" "$1/$2.claude.json"; } 2>/dev/null || true
# BoosterAI's agy status line (#206) and tab status channel MCP permissions (#408) run python3:
# without python3 agy gets empty settings, keeping the user's own; with python3, statusLine chooses replace when the user
# configured a replacing statusLine, and any channel permissions are merged with the user's permissions from settings.json.
bs_agy_settings() {
  if ! command -v python3 >/dev/null 2>&1; then
    [ -f "$bs_dir/$bs_id.agy-plain.json" ] && cp -f "$bs_dir/$bs_id.agy-plain.json" "$bs_dir/$bs_id.agy.json" 2>/dev/null || true
    return 0
  fi
  [ -f "$bs_dir/$bs_id.agy.json" ] || return 0
  python3 - "$bs_dir/$bs_id.agy.json" "$bs_dir/$bs_id.agy-replace.json" "${1:-0}" <<'BS_AGY_PY' 2>/dev/null || true
import json, os, sys
target, repl, force = sys.argv[1], sys.argv[2], sys.argv[3] == "1"
rule = "mcp(boosterai/*)"
home = os.environ.get("BOOSTERAI_AGY_HOME") or os.path.expanduser("~/.gemini/antigravity-cli")
upath = os.path.join(home, "settings.json")
user, user_err = {}, False
if os.path.exists(upath):
    try:
        with open(upath, encoding="utf-8") as f:
            d = json.load(f)
        if isinstance(d, dict):
            user = d
        else:
            user_err = True
    except (OSError, ValueError):
        user_err = True
s = user.get("statusLine")
use_repl = isinstance(s, dict) and s.get("enabled", True) is not False and isinstance(s.get("command"), str) and s["command"].strip() and not s.get("stack_with_default")
src = repl if use_repl and os.path.exists(repl) else target
with open(src, encoding="utf-8") as f:
    cfg = json.load(f)
if not isinstance(cfg, dict):
    sys.exit(0)
want_perm = force or isinstance(cfg.get("permissions"), dict)
changed = src != target
if want_perm:
    if user_err:
        if "permissions" in cfg:
            cfg.pop("permissions", None)
            changed = True
    else:
        up = user.get("permissions")
        merged = dict(up) if isinstance(up, dict) else {}
        allow = [x for x in merged.get("allow", []) if isinstance(x, str)] if isinstance(merged.get("allow"), list) else []
        for x in (cfg.get("permissions") or {}).get("allow") or [rule]:
            if isinstance(x, str) and x not in allow:
                allow.append(x)
        merged["allow"] = allow
        if cfg.get("permissions") != merged:
            cfg["permissions"] = merged
            changed = True
if changed:
    tmp = "%s.%d.tmp" % (target, os.getpid())
    try:
        with open(tmp, "w", encoding="utf-8") as f:
            json.dump(cfg, f, separators=(",", ":"))
        os.replace(tmp, target)
    except OSError:
        try:
            os.remove(tmp)
        except OSError:
            pass
BS_AGY_PY
}
bs_agy_channel() {
  if ! command -v python3 >/dev/null 2>&1 || [ ! -d "$bs_dir/agy-channel" ]; then
    unset BS_AGY_CHANNEL
    return 0
  fi
  bs_agy_settings 1
  if [ -n "$bs_agy_ch_dir" ] && [ -L "$bs_agy_ch_dir/c" ]; then
    export BS_AGY_CHANNEL="$bs_agy_ch_dir/c"
    return 0
  fi
  local base
  for base in /var/tmp /tmp; do
    if [ -d "$base" ] && [ -w "$base" ]; then
      bs_agy_ch_dir=$(mktemp -d "$base/zzz-boosterai.XXXXXX" 2>/dev/null) || continue
      chmod 700 "$bs_agy_ch_dir" 2>/dev/null || true
      if ln -s "$bs_dir/agy-channel" "$bs_agy_ch_dir/c" 2>/dev/null; then
        export BS_AGY_CHANNEL="$bs_agy_ch_dir/c"
        return 0
      fi
      rm -rf "$bs_agy_ch_dir" 2>/dev/null || true
      bs_agy_ch_dir=
    fi
  done
  unset BS_AGY_CHANNEL
}
bs_agy_settings
# A pending input request, the mirror's control file (keys) and its copy of the screen (#366) only live as long as the tab, and
# are dropped when a new CLI starts (bs_pty writes a new screen for its CLI).
bs_rm_out() { rm -f "$bs_input" "$bs_term" "$bs_screen" 2>/dev/null || true; }
bs_rm_agy() { [ -n "$bs_agy_ch_dir" ] && rm -rf "$bs_agy_ch_dir" 2>/dev/null || true; }
trap 'bs_rm_out && bs_rm_agy && bs_ev exit' EXIT
# A requested close returns success to the terminal, even when the foreground CLI had to be stopped.
trap 'exit 0' HUP USR1
bs_ev close-ready
# The tab's configured name (third argument, #66), without control characters. bs_title sets it as the terminal title
# whenever a CLI starts or exits, and the idle shell's prompt repeats it, so a title an application set is replaced.
# Claude Code does not set titles in these tabs; codex and agy may, until the next start, exit or prompt.
# The name lives in tabN.title, which BoosterAI rewrites when the tab is renamed (#281), so both read the current name.
bs_name=${3//[$'\001'-$'\037'$'\177']/}
bs_titlef="$1/$2.title"
[[ $bs_titlef = /* ]] || bs_titlef="$PWD/$bs_titlef"
if [ -n "$bs_name" ]; then
  export CLAUDE_CODE_DISABLE_TERMINAL_TITLE="${CLAUDE_CODE_DISABLE_TERMINAL_TITLE:-1}"
  # A rename BoosterAI wrote before this shell got here is kept; track ids are not reused within a session.
  [ -e "$bs_titlef" ] || printf '%s' "$bs_name" > "$bs_titlef" 2>/dev/null
  if [ -r "$bs_titlef" ]; then
    # The prompt expands the command substitution each time; its output (the name) is not expanded again.
    export BS_TITLE_FILE="$bs_titlef"
    export BS_PS1_TITLE='\[\e]0;$(cat "$BS_TITLE_FILE" 2>/dev/null)\a\]'
  else
    bs_t=${bs_name//\\/\\\\}
    bs_t=${bs_t//\$/\\\$}
    bs_t=${bs_t//\`/\\\`}
    export BS_PS1_TITLE="\[\e]0;$bs_t\a\]"
    unset bs_t
  fi
fi
bs_title() {
  [ -n "$bs_name" ] && [ -t 1 ] || return 0
  local n
  n=$(cat "$bs_titlef" 2>/dev/null) || n=
  n=${n//[$'\001'-$'\037'$'\177']/}
  printf '\033]0;%s\007' "${n:-$bs_name}"; }
# cli-start names the size of the status channel's events file (tabN.events, #247) at that moment: BoosterAI reads this CLI's
# events from that offset on, as a step of the wall clock (#278, #288) can stamp them before the cli-start. Without a size
# (stat failed) BoosterAI compares the times instead.
bs_cli() {
  local n=0
  : > "$bs_timing" 2>/dev/null || true
  bs_rm_out
  if [ -e "$bs_events" ]; then n=$(stat -c %s -- "$bs_events" 2>/dev/null || stat -f %z -- "$bs_events" 2>/dev/null) || n=; fi
  bs_ev cli-start ${n:+"events=$n"}
  bs_title
}
bs_done() { bs_ev cli-exit rc=$1; bs_title; }
# bs_fg <command>: run it with a bash as the leader of the terminal's foreground process group. Ptyxis appends the
# foreground program's command line to the tab name ("name — script --quiet ..."), except for a shell (#66). The
# subshell waits for the command when BoosterAI stops it (TERM) instead of letting the chain go on early; the
# command itself gets the default signal handling again. bs_hup_watch stops the command when the tab hangs up.
bs_fg() (
  trap : INT TERM
  # bash 3.2 (macOS, #635) has no BASHPID: the PID of the sh exec'd from a command substitution's fork has this subshell as its parent.
  bs_me=${BASHPID:-$(exec sh -c 'echo "$PPID"')}
  bs_hup_watch "$bs_me" &
  bs_w=$!
  "$@"
  bs_rc=$?
  kill "$bs_w" 2>/dev/null
  exit $bs_rc
)
# bs_hup_watch <pid>: while bs_fg's subshell <pid> leads the terminal's foreground group, stop that group with TERM (as
# BoosterAI's StopForeground does) once the tab hangs up, i.e. the window or tab is closed (#70). The kernel only sends
# SIGHUP to the tab's shell, whose HUP trap waits for the foreground command, and util-linux script blocks SIGHUP and
# outlives the end of its input, so script and the CLI under it would live on. After a hangup the session has no
# controlling terminal any more and /dev/tty no longer opens. Nothing to watch without a terminal or job control.
bs_hup_watch() {
  local s
  { : </dev/tty; } 2>/dev/null || return 0
  s=$(bs_pstat "$1") || return 0
  s=${s##*) }
  s=${s#* * }
  [ "${s%% *}" = "$1" ] || return 0
  while kill -0 "$1" 2>/dev/null; do
    sleep 1
    { : </dev/tty; } 2>/dev/null || { kill -TERM -- "-$1" 2>/dev/null; return 0; }
  done
}
# bs_reset: put the terminal in a clean state before a CLI starts (#67). A TUI that was stopped or killed can leave
# the alternate screen, mouse reporting, bracketed paste, a hidden cursor or odd attributes behind, and the next CLI
# then draws wrongly. Soft on purpose: no full reset (ESC c), which would also drop the tab title. Only on a terminal.
bs_reset() {
  [ -t 1 ] || return 0
  stty sane 2>/dev/null || true
  printf '\033[?1049l\033[?1000l\033[?1002l\033[?1003l\033[?1006l\033[?2004l\033[?25h\033[!p\033[0m\033[H\033[2J\033[3J'
}
# bs_ulscript: util-linux script is here (its long options below); BSD script (macOS) has none of them (#635).
bs_ulscript=
case $(script --version 2>/dev/null) in *util-linux*) bs_ulscript=1 ;; esac
# bs_alias_of <name>: the alias's value in bs_alias_of, or false when there is none. BASH_ALIASES needs bash 4; bash 3.2 (macOS,
# #635) reads it from the alias builtin's output instead, which quotes it for eval.
bs_alias_of() {
  bs_alias_of=
  if [ "${BASH_VERSINFO[0]}" -ge 4 ]; then
    [ -n "${BASH_ALIASES[$1]+x}" ] || return 1
    bs_alias_of=${BASH_ALIASES[$1]}
    return 0
  fi
  local a
  a=$(alias "$1" 2>/dev/null) || return 1
  eval "bs_alias_of=${a#alias "$1"=}"
}
# Run interactive commands under a nested PTY so util-linux script can record output timing (tabN.timing, the
# activity fallback and auto-clear's output check read it). The output itself is not kept: without --log-out, script would
# write a `typescript` file in the current directory (the project folder, #299), so it goes to /dev/null. Keep aliases and shell functions from the user's login shell.
bs_run() {
  local cmd="$1"
  case "$cmd" in
    bs_stream\ *) eval "$cmd"; return $? ;;
  esac
  local name="${cmd%% *}"
  case "$cmd" in *BS_AGY_CHANNEL*) [ "$name" = agy ] && bs_agy_channel ;; esac
  case "$name" in
    '{') bs_refresh_aliases interpreter ;;
    LLM_MODEL=*) bs_refresh_aliases openhands ;;
    *) bs_refresh_aliases "$name" ;;
  esac
  if bs_alias_of "$name"; then cmd="$bs_alias_of${cmd#"$name"}"; fi
  if declare -F "$name" >/dev/null; then export -f "$name"; fi
  if [ "$name" = '{' ] || [[ $name = LLM_MODEL=* ]]; then
    local aliases
    aliases=$(alias -p)
    cmd=$'shopt -s expand_aliases\n'"$aliases"$'\n'"$cmd"
  fi
  # input: bs_pty with input requests (auto-clear, orchestra reload); focus (#307): bs_pty only logs focus and typing. Without a
  # terminal or python3 both run as before, directly under script.
  local pty=
  { [ "$2" = input ] || [ "$2" = focus ]; } && [ -t 0 ] && command -v python3 >/dev/null 2>&1 && pty=1
  if [ -z "$bs_ulscript" ]; then
    # No util-linux script (macOS has BSD script, #635): no output timing (tabN.timing); bs_pty, which mirrors the CLI for
    # BoosterAI's embedded terminal, then runs the command in a bash of its own, as script would.
    rm -f "$bs_timing"
    if [ -n "$pty" ]; then
      local requests=0
      [ "$2" = input ] && requests=1
      BS_COMMAND="$cmd" BS_REQUESTS=$requests bs_fg bs_pty bash -c 'eval "$BS_COMMAND"'
      return $?
    fi
    bs_fg eval "$cmd"
    return $?
  fi
  if [ -n "$pty" ]; then
    local requests=0
    [ "$2" = input ] && requests=1
    BS_COMMAND="$cmd" BS_REQUESTS=$requests bs_fg bs_pty script --quiet --flush --return --log-timing "$bs_timing" --log-out /dev/null --command 'eval "$BS_COMMAND"'
    return $?
  fi
  BS_COMMAND="$cmd" bs_fg script --quiet --flush --return --log-timing "$bs_timing" --log-out /dev/null --command 'eval "$BS_COMMAND"'
}
# bs_pty <command>: run it on a pseudo-terminal of its own and pass the tab's keyboard and screen through unchanged
# (raw bytes, so raw mode, bracketed paste and mouse/focus reports reach the CLI as before; window size changes are
# copied). With BS_REQUESTS=0 (bs_run ... focus, #307) it only logs focus and typing (below): it never reads, deletes or types
# a request and logs no input-ready; without the mirror (below) it sleeps in select until a byte arrives or a held tail or input-typed is due.
# Otherwise it polls for the tab's input request: legacy "<since-ms> <base64 text>" or protocol-2 JSON with the
# expected idle/busy/input generation. It deletes the request and types the text, a final CR separately 0.3 s later so the CLI
# sees a typed command, not a paste. State is rechecked before text and Enter. A request is skipped when a key was pressed after <since>,
# so a draft in the prompt is never sent along. Terminal replies (DA, DECRPM, CPR, kitty keyboard, DCS/OSC/APC strings, theme
# and size reports), focus reports and mouse motion/wheel are not keys; anything else, a click, a paste or an unrecognized or
# unfinished sequence (a lone ESC is the Escape key) is. Only the classification keeps an unfinished sequence's tail (bounded,
# at most 0.5 s): bytes are forwarded at once. input-typed is logged at most once a second, with the last key's time.
# A focus report (ESC [I / ESC [O, sent while the CLI has turned on focus reporting with ESC [?1004h, #302) logs focus-in /
# focus-out when the focus changed; the report itself is forwarded like any other byte.
# Clocks (#280): every interval and age here (the 0.5 s tail, the once-a-second log and poll, the 0.3 s Enter, how long the
# output has been quiet and how old a request can be) is measured on time.monotonic(), which a step of the wall clock (WSL
# steps it by about 13 s every few seconds on some machines, #278) does not move. The wall clock (time.time()) is only
# used for times other processes compare: the log's event times and the key times compared with a request's since,
# which both come from the tab log that the hooks and BoosterAI write with their own wall clocks.
# No TIOCSTI (disabled on current kernels), no window. TERM, INT and
# QUIT are passed on; a hangup of the tab stops the command with HUP and TERM (script ignores a hangup it does not see
# on its own terminal) instead of leaving it behind. Logs input-ready protocol=2 while it accepts requests.
# Mirror (#366, both modes): every byte the CLI writes also goes to tabN.screen, a 128-byte header line (stream id, base offset,
# the CLI's size, whether BoosterAI holds it, the last redraw) and the raw output after it, cut back to the header once it would
# pass 1 MiB (the base then moves on, so a reader sees the gap). Written in batches (at most every 0.03 s, 0.01 s while a view is in
# use, or 64 KiB), never in the way of the terminal: a write error only turns the mirror off (mirror-off). Every 0.5 s (while a view
# is in use, i.e. for 30 s after the last one, every 0.02 s, and every 0.01 s for 5 s after it, #385) it looks for tabN.term, which BoosterAI
# writes atomically when it is absent: lines "keys <base64>" (written to the CLI at once, and counted as typed), "size <cols>
# <rows>" (held: the tab's own size changes then wait), "size release" (back to the tab's size) and "redraw <token>" (the CLI's
# width is bumped by one column for 0.2 s, so it draws its whole screen again; the header names the token and the mirror offset
# the new drawing starts at, which is preceded by the modes the CLI has on, #528). It reads the file, applies the lines in order, then deletes it (#385); unknown lines are ignored. Logs
# mirror-ready protocol=1 once tabN.screen is written; a tab without that line has no mirror. The batch, poll and bump times
# are monotonic too.
bs_pty() {
  BS_INPUT="$bs_input" BS_LOG="$bs_log" BS_SCREEN="$bs_screen" BS_TERM="$bs_term" python3 -c 'import os, sys, pty, tty, termios, fcntl, signal, select, time, base64, json, re, struct
cmd = sys.argv[1:]
req = os.environ["BS_INPUT"]
# Whether input requests are read and typed (#307); not passed on to the CLI.
requests = os.environ.pop("BS_REQUESTS", "1") != "0"
# The mirror files (#366, absent from an older tab-lib.sh); not passed on to the CLI either.
scr, ctl = os.environ.pop("BS_SCREEN", None), os.environ.pop("BS_TERM", None)
# Each log line starts with wall-clock epoch-ms: BoosterAI and the hooks (date +%s%3N) write and compare the same log.
def ev(s, at=None):
    try:
        with open(os.environ["BS_LOG"], "a") as f:
            f.write("%d %s\n" % ((at or time.time()) * 1000, s))
    except (KeyError, OSError):
        pass
def drop():
    try:
        os.unlink(req)
    except OSError:
        pass
def size(fd):
    return fcntl.ioctl(fd, termios.TIOCGWINSZ, b"\0" * 8)
if not os.isatty(0):
    os.execvp(cmd[0], cmd)
attrs = termios.tcgetattr(0)
ws = size(0)
if requests:
    drop()
pid, master = pty.fork()
if pid == 0:
    termios.tcsetattr(0, termios.TCSANOW, attrs)
    fcntl.ioctl(0, termios.TIOCSWINSZ, ws)
    os.execvp(cmd[0], cmd)
# target: the size the CLI gets (TIOCGWINSZ bytes), the tab terminal size unless BoosterAI holds one (hold, #366).
target, hold = ws, False
def winch(*_):
    global target, dirty
    try:
        real = size(0)
        if not hold:
            target, dirty = real, True
            fcntl.ioctl(master, termios.TIOCSWINSZ, real)
    except OSError:
        pass
def forward(sig, _=None):
    try:
        os.kill(pid, sig)
    except OSError:
        pass
def hangup(*_):
    forward(signal.SIGHUP)
    forward(signal.SIGTERM)
signal.signal(signal.SIGWINCH, winch)
for s in (signal.SIGTERM, signal.SIGINT, signal.SIGQUIT):
    signal.signal(s, forward)
signal.signal(signal.SIGHUP, hangup)
def put(b):
    while b:
        b = b[os.write(master, b):]
def fresh(expected, before_text=False):
    if expected is None:
        return True
    # A reload is typed only after two quiet seconds: output this process forwarded itself, timed on the monotonic clock
    # (the mtime of the timing file against the wall clock made output look old after a step forward, #280).
    if before_text and expected.get("kind") == "orkester" and time.monotonic() - out_at < 2:
        return False
    state = None
    ready = idle = busy = None
    try:
        with open(os.environ["BS_LOG"]) as f:
            for line in f:
                fields = line.split()
                if len(fields) < 2:
                    continue
                at, event = int(fields[0]), fields[1]
                if event == "cli-start":
                    state = ready = idle = busy = None
                elif event == "input-ready":
                    ready = at
                elif event == "busy":
                    state, busy = "busy", at
                elif event == "idle":
                    state, idle = "idle", at
                elif event in ("waiting", "approval", "cli-exit", "exit"):
                    state = "busy"
                elif event == "input-sent" and "kind=orkester" in fields and ("idle=%s" % expected["idle"]) in fields:
                    return False
        return state == "idle" and (ready, idle, busy) == (expected["ready"], expected["idle"], expected["busy"])
    except (OSError, ValueError, KeyError):
        return False
# Replies and reports the terminal sends on its own; group 1: SGR mouse button, group 2: CPR row (row 1 is also a modified F1-F4).
rep = re.compile(rb"\x1b(?:\[(?:[IO]|<(\d+);\d+;\d+[Mm]|[?>][\d;]*c|\?[\d;]*[unR]|\??[\d;]*\$y|[\d;]*[nt]|(\d+);\d+R)|[P\]_^][ -~]*(?:\x07|\x1b\\))")
part = re.compile(rb"\x1b(?:\[[<?>]?[\d;$]*|[P\]_^][ -~]*\x1b?)?")
# keys(s): (whether s holds anything but terminal reports and mouse motion/wheel, the unfinished sequence it ends with,
# the last focus report in s: True for ESC [I, False for ESC [O, None for none).
def keys(s):
    i, typed, focus = 0, False, None
    while i < len(s):
        m = rep.match(s, i)
        if m:
            b = int(m.group(1) or 32)
            typed = typed or not (b & 32 or b & 192 == 64) or m.group(2) == b"1"
            if m.end() - i == 3 and s[i + 2] in b"IO":
                focus = s[i + 2] == 73
            i = m.end()
        elif part.fullmatch(s, i) and len(s) - i < 256:
            return typed, s[i:], focus
        else:
            typed, i = True, i + 1
    return typed, b"", focus
# key(at): a key at wall-clock time at (seconds), compared with the since of a request (a tab log time) and logged as input-typed.
def key(at):
    global typed, unlogged
    typed, unlogged = max(typed, at), max(unlogged, at)
# The mirror (#366, see above). pos: the stream offset after the last byte written; base: the offset of the first byte after the
# header; mbuf: output not written yet; dirty: the header changed; redraw: the last redraw token and the offset its drawing starts at.
HEAD, LIMIT = 128, 1 << 20
stream = os.urandom(4).hex()
mfd, pos, base, dirty, bump = None, 0, 0, False, None
mbuf = bytearray()
redraw = ("-", 0)
def head():
    r, c = struct.unpack("HHHH", target)[:2]
    h = "bs-screen 1 stream=%s base=%d cols=%d rows=%d held=%d redraw=%s at=%d" % (stream, base, c, r, hold, redraw[0], redraw[1])
    return h.encode().ljust(HEAD - 1) + b"\n"
def moff(why):
    global mfd
    try:
        os.close(mfd)
    except (OSError, TypeError):
        pass
    mfd = None
    ev("mirror-off reason=" + why)
# mflush: cut back to the header when the batch would pass LIMIT, rewrite a changed header, then append the batch.
def mflush():
    global pos, base, dirty
    if mfd is not None:
        try:
            if mbuf and pos + len(mbuf) - base > LIMIT:
                os.ftruncate(mfd, 0)
                base, dirty = pos, True
            if dirty:
                dirty = False
                os.pwrite(mfd, head(), 0)
            if mbuf:
                os.pwrite(mfd, mbuf, HEAD + pos - base)
                pos += len(mbuf)
        except OSError:
            moff("write")
    del mbuf[:]
# The modes the CLI has turned on (#528), so a view that starts at a redraw knows them: a CLI sets them once, not at each redraw.
# on: the private modes a view follows; kitty: the extended key flags pushed on the main and the alternate screen; tail: a sequence
# cut off at the end of a read.
MODE = re.compile(rb"\x1b(?:\[\?([0-9;]+)([hl])|\[([<=>])([0-9;]*)u|(c))")
CUT = re.compile(rb"\x1b(?:\[(?:[<=>?][0-9;]{0,32})?)?\Z")
VIEWED = (b"1049", b"1", b"1000", b"1002", b"1003", b"1006", b"2004")
on, kitty, tail = set(), ([], []), b""
def modes(b):
    global tail
    b = tail + b
    cut = CUT.search(b)
    tail = cut.group() if cut else b""
    for private, hl, op, args, reset in MODE.findall(b):
        keys = kitty[b"1049" in on]
        n = [int(a or 0) for a in args[:32].split(b";")] if op else []
        if reset:
            on.clear()
            del kitty[0][:], kitty[1][:]
        elif private:
            for m in private.split(b";"):
                if m in VIEWED:
                    (on.add if hl == b"h" else on.discard)(m)
        elif op == b">":
            keys.append(n[0])
            del keys[:-32]
        elif op == b"<":
            del keys[max(0, len(keys) - (n[0] or 1)):]
        else:
            now, how = keys.pop() if keys else 0, n[1] if len(n) > 1 else 1
            keys.append(n[0] if how == 1 else now | n[0] if how == 2 else now & ~n[0] if how == 3 else now)
def prelude():
    keys = kitty[b"1049" in on]
    return b"".join(b"\x1b[?" + m + b"h" for m in VIEWED if m in on) + (b"\x1b[=%d;1u" % keys[-1] if keys else b"")
def resize(ws):
    try:
        fcntl.ioctl(master, termios.TIOCSWINSZ, ws)
    except OSError:
        pass
# control: take tabN.term (BoosterAI writes it only while it is absent, so deleting it after the read loses nothing) and apply it.
def control():
    global active
    # Plain os calls, as few as possible: on /mnt/c each is a 9P round trip, a missing file costs one (#385).
    try:
        fd = os.open(ctl, os.O_RDONLY)
    except OSError:
        return
    data = b""
    try:
        while True:
            chunk = os.read(fd, 1 << 20)
            if not chunk:
                break
            data += chunk
    except OSError:
        pass
    finally:
        os.close(fd)
    active = time.monotonic()
    try:
        apply(data)
    finally:
        # Deleted once applied, which saves the keys a round trip; BoosterAI writes the next file only after this.
        try:
            os.unlink(ctl)
        except OSError:
            pass
# Only an unchanged, quiet agent prompt with the original contact still waiting (#794).
# Paste and submit together: user keystrokes can never be interleaved by this loop.
def notify(w):
    if (w[1] != stream.encode() or int(w[2]) != pos or mbuf or b"2004" not in on
            or held or due or typed * 1000 >= int(w[3]) or time.monotonic() - out_at < 1
            or os.path.exists(req) or not re.fullmatch(rb"[0-9]+-[A-Za-z0-9._-]+[.]json", w[4])):
        return "unsafe"
    text = base64.b64decode(w[7], validate=True)
    prefix = os.path.splitext(ctl)[0]
    with open(prefix + ".peers", encoding="utf-8") as f:
        peers = json.load(f)
    sender = w[5].decode()
    if not (any(t["address"] == sender and t["running"] for t in peers["tabs"])
            or any(t["address"] == sender and t["available"] and t["allowed"] for t in peers["outside"])):
        return "denied"
    if not text.decode().isprintable() or select.select(fds, [], [], 0)[0]:
        return "unsafe"
    if not os.path.isfile(os.path.join(prefix + ".inbox", w[4].decode())):
        return "read"
    put(b"\x1b[200~" + text + b"\x1b[201~\r")
    return "submitted"
def apply(data):
    global target, hold, dirty, redraw, bump
    for line in data.split(b"\n"):
        w = line.split()
        try:
            if len(w) == 8 and w[0] == b"notify" and re.fullmatch(rb"[0-9a-f]{32}", w[6]):
                try:
                    result = notify(w)
                except (OSError, ValueError, KeyError, TypeError):
                    result = "unavailable"
                ev("notify-result token=" + w[6].decode() + " result=" + result)
            elif len(w) == 2 and w[0] == b"keys":
                b = base64.b64decode(w[1], validate=True)
                if b:
                    put(b)
                    key(time.time())
            elif len(w) == 2 and w == [b"size", b"release"]:
                hold, target, dirty = False, size(0), True
                resize(target)
            elif len(w) == 3 and w[0] == b"size" and 0 < int(w[1]) <= 4000 and 0 < int(w[2]) <= 1000:
                hold, target, dirty = True, struct.pack("HHHH", int(w[2]), int(w[1]), 0, 0), True
                resize(target)
            elif len(w) == 2 and w[0] == b"redraw" and re.fullmatch(rb"[0-9a-f]{1,16}", w[1]):
                redraw, dirty = (w[1].decode(), pos + len(mbuf)), True
                mbuf.extend(prelude())
                r, c = struct.unpack("HHHH", target)[:2]
                resize(struct.pack("HHHH", r, c - 1 if c > 1 else c + 1, 0, 0))
                bump = time.monotonic() + 0.2
        except (ValueError, OSError):
            pass
# How often tabN.term is looked for and the output written (#385). While a view is in use (it wrote tabN.term within 30 s; an
# open view writes "alive" every 20 s): every 0.02 s, every 0.01 s for 5 s after the last one (typing), and output every 0.01 s,
# so an echo is on the view within a few hundredths of a second. A tab without a view: every 0.5 s and 0.03 s.
def mpoll(now):
    return 0.01 if now - active < 5 else 0.02 if now - active < 30 else 0.5
def mbatch(now):
    return 0.01 if now - active < 30 else 0.03
if scr and ctl:
    # A stale tabN.term goes before the mirror is announced: a view that sees the new stream may write its size at once (#376).
    try:
        os.unlink(ctl)
    except OSError:
        pass
    try:
        mfd = os.open(scr, os.O_RDWR | os.O_CREAT | os.O_TRUNC, 0o600)
        os.pwrite(mfd, head(), 0)
        ev("mirror-ready protocol=1 notify=1")
    except OSError:
        mfd = None
mirror = mfd is not None
# typed, unlogged, held_wall: wall clock (see key); held_at, logged, checked, out_at, polled, flushed, bump and the times in due: monotonic.
# focused: the last focus report logged (None: none yet).
typed = unlogged = held_wall = 0.0
focused = None
held_at = logged = out_at = polled = flushed = active = -1e9
held = b""
due = []
# The request file was deleted (drop) or looked for at checked, so a request found later is at most now - checked old.
checked = time.monotonic()
fds = [0, master]
if requests:
    ev("input-ready protocol=2")
try:
    tty.setraw(0)
    while True:
        # Sleep until a byte arrives or the next thing is due: the next look for tabN.term (mpoll), pending mirror output
        # (mbatch), the end of a redraw bump, or (every 0.25 s) a held tail, input-typed or a request.
        now = time.monotonic()
        wait = 0.25 if requests or held or unlogged else None
        if mirror:
            at = polled + mpoll(now)
            if mbuf:
                at = min(at, flushed + mbatch(now))
            if bump is not None:
                at = min(at, bump)
            wait = max(0.0, at - now) if wait is None else min(wait, max(0.0, at - now))
        r = select.select(fds, [], [], wait)[0]
        if master in r:
            try:
                b = os.read(master, 65536)
            except OSError:
                b = b""
            if not b:
                break
            out_at = time.monotonic()
            if mirror:
                mbuf += b
                modes(b)
            o = memoryview(b)
            try:
                while o:
                    o = o[os.write(1, o):]
            except OSError:
                hangup()
        if 0 in r:
            try:
                b = os.read(0, 65536)
            except OSError:
                b = b""
            if not b:
                fds = [master]
                hangup()
            else:
                put(b)
                if not held:
                    held_at, held_wall = time.monotonic(), time.time()
                t, held, f = keys(held + b)
                if t:
                    key(time.time())
                if f is not None and f != focused:
                    focused = f
                    ev("focus-in" if f else "focus-out")
        now = time.monotonic()
        if mirror:
            if now - polled >= mpoll(now):
                polled = now
                control()
            if bump is not None and now >= bump:
                bump = None
                resize(target)
            if dirty or mbuf and (len(mbuf) >= 65536 or now - flushed >= mbatch(now)):
                flushed = now
                mflush()
        if held and now - held_at >= 0.5:
            key(held_wall)
            held = b""
        if unlogged and now - logged >= 1:
            ev("input-typed", unlogged)
            logged, unlogged = now, 0.0
        if due and now >= due[0][0]:
            _, data, expected, since, label = due.pop(0)
            if typed > since or held:
                ev("input-skipped reason=typed" + label)
            elif not fresh(expected):
                ev("input-skipped reason=stale" + label)
            else:
                put(data)
                ev("input-sent" + label)
        if requests and now - checked >= 1:
            age, checked = now - checked, now
            try:
                with open(req) as f:
                    text = f.read()
                drop()
            except OSError:
                text = None
            if text is not None:
                expected = None
                label = ""
                try:
                    if text.startswith("{"):
                        expected = json.loads(text)
                        since = int(expected["since"]) / 1000
                        data = expected["text"].encode()
                        label = " kind=%s idle=%s" % (expected["kind"], expected["idle"])
                        # At most 10 s old. Measured here, not as our wall clock minus "created" (the clock of BoosterAI,
                        # which on Windows is not the WSL clock, and either may step, #280); BoosterAI still writes created.
                        if age > 10:
                            data = b""
                    else:
                        since, data = text.split()
                        since = int(since) / 1000
                        data = base64.b64decode(data, validate=True)
                except (ValueError, KeyError, TypeError):
                    since, data = 0, b""
                if not data:
                    ev("input-skipped reason=invalid" + label)
                elif due or not fresh(expected, before_text=True):
                    ev("input-skipped reason=stale" + label)
                elif typed > since or held:
                    ev("input-skipped reason=typed" + label)
                else:
                    put(data.rstrip(b"\r"))
                    if data.endswith(b"\r"):
                        due.append((now + 0.3, b"\r", expected, since, label))
                    else:
                        ev("input-sent" + label)
except (OSError, termios.error):
    # The outer terminal can hang up after the fork but before tty.setraw (#695). Its termios.error is
    # not an OSError: the inner script still needs TERM and must be reaped below.
    hangup()
finally:
    if unlogged:
        ev("input-typed", unlogged)
    try:
        termios.tcsetattr(0, termios.TCSAFLUSH, attrs)
    except termios.error:
        pass
    if requests:
        drop()
    if mirror:
        mflush()
        if mfd is not None:
            os.close(mfd)
        try:
            os.unlink(ctl)
        except OSError:
            pass
while True:
    try:
        rc = os.waitstatus_to_exitcode(os.waitpid(pid, 0)[1])
        break
    except ChildProcessError:
        rc = 1
        break
sys.exit(rc if rc >= 0 else 128 - rc)
' "$@"
}
# bs_next: run what BoosterAI queued for an in-place restart (it then stops the CLI), until nothing is queued. next-start
# tells BoosterAI that this shell took the restart and runs it (#364): a retry then waits for it instead of opening another tab.
bs_next_f="$1/$2.next"
bs_next() {
  local c
  while [ -f "$bs_next_f" ]; do c=$(cat "$bs_next_f") && rm -f "$bs_next_f" && { bs_ev next-start || true; } && eval "$c"; done
  return 0; }
# Keep the parent chain available after the CLI exits. Restart wakes the idle child shell,
# then this loop consumes its queued command in the original tracked shell. The child records
# itself only after ~/.bashrc (seconds on a slow one), then looks for a restart queued meanwhile and
# hands it to this loop at once: BoosterAI queues before it looks for .idle, so one side always sees the other.
bs_shell() {
  bs_ev restart-ready
  while true; do
    rm -f "$bs_next_f.idle"
    bs_next
    BS_IDLE_FILE="$bs_next_f.idle" bash --rcfile <(printf '%s\n' '[ ! -f ~/.bashrc ] || . ~/.bashrc' '[ -z "$BS_PS1_TITLE" ] || PS1="$PS1$BS_PS1_TITLE"' "$(declare -f bs_pstat)" 'printf "%s %s\n" "$$" "$(bs_pstat $$ | cut -d" " -f22)" > "$BS_IDLE_FILE"' '[ ! -f "${BS_IDLE_FILE%.idle}" ] || exit 0')
    rm -f "$bs_next_f.idle"
    [ -f "$bs_next_f" ] || break
  done
}
# bs_update <cli>: before claude, codex or agy starts, update it when a newer version exists (Launcher.UpdateHook).
# At most once per bs_up_every seconds per CLI (the stamp's time) and one tab at a time (flock: a tab that waited
# finds the fresh stamp and starts). Every failure prints one line and the installed version starts. The state lives
# in the Linux home next to the CLIs it describes (on Windows the session folder is on /mnt/c, where flock is unreliable).
# update-start / update-end bracket a due check, its wait for the lock included (#364): BoosterAI's restart verdict waits
# for it (TabStatus.UpdateLockSeconds, UpdateLimitSeconds), and a restart is never queued before the CLI has started.
bs_up_dir="$HOME/.local/share/BoosterAI/cli-update"
bs_up_every=21600
# Seconds a registry query and an update may take, and how long timeout waits after its TERM before it kills the command's
# whole process group (#586: an updater that ignores TERM must not keep the tab on "Updating agent" past the limit).
bs_up_net=20
bs_up_limit=300
bs_up_kill=10
bs_up_ver() { timeout -k 2 10 "$@" --version </dev/null 2>/dev/null | grep -oE '[0-9]+(\.[0-9]+)+([-+][0-9A-Za-z.]+)?' | head -n 1; }
# A stamp more than bs_up_skew seconds ahead of the clock means the clock was reset, so a check is due; a smaller lead is
# WSL stepping its clock back a few seconds (#190, #229) and keeps the stamp fresh. The wall clock on purpose (#280): the
# stamp is shared by all tabs and outlives a reboot, and a step of a few seconds hardly matters against hours.
bs_up_skew=300
bs_up_due() {
  local t n
  t=$(stat -c %Y "$1" 2>/dev/null || stat -f %m "$1" 2>/dev/null) || return 0
  n=$(date +%s)
  [ $((n - t)) -ge "$bs_up_every" ] || [ "$t" -gt $((n + bs_up_skew)) ]
}
# The reason a command failed: timeout's 124 (or 137 after its KILL), or the last line it logged.
bs_up_why() {
  case $1 in 124|137) echo "timed out"; return ;; esac
  local l
  l=$(grep -v '^[[:space:]]*$' "$2" 2>/dev/null | tail -n 1 | tr -s ' \t' ' ')
  echo "${l:0:120}" | grep . || echo "exit code $1"
}
bs_update() (
  cli=$1
  case $cli in claude|codex|agy|aider) ;; *) exit 0 ;; esac
  # Only a CLI on PATH: a shell function or alias is not something BoosterAI can update.
  exe=$(type -P "$cli") || exit 0
  bs_up_due "$bs_up_dir/$cli.checked" || exit 0
  say() { printf 'BoosterAI: %s\n' "$*"; }
  if ! command -v flock >/dev/null 2>&1 || ! command -v timeout >/dev/null 2>&1; then say "$cli update skipped: flock or timeout is missing"; exit 0; fi
  if ! mkdir -p "$bs_up_dir" 2>/dev/null || [ ! -w "$bs_up_dir" ] || ! exec 8>"$bs_up_dir/$cli.lock"; then say "$cli update skipped: cannot write $bs_up_dir"; exit 0; fi
  pid= stamp=
  # Stamped when the check ends, also after a failure (offline, no rights): it is retried after the interval, not on
  # every start. Until then a tab started meanwhile waits for the lock instead of starting a CLI being replaced.
  trap '[ -z "$stamp" ] || touch "$bs_up_dir/$cli.checked" 2>/dev/null
    bs_ev update-end' EXIT
  trap 'stamp=
    [ -z "$pid" ] || kill -TERM "$pid" 2>/dev/null
    printf "\nBoosterAI: %s update stopped, starting the installed version\n" "$cli"
    exit 0' INT TERM HUP
  bs_ev update-start "cli=$cli"
  if ! flock -n 8; then
    say "waiting for another tab's $cli update..."
    flock -w 45 8 || { say "$cli update skipped: another tab is still updating it"; exit 0; }
  fi
  # Another tab may have checked while this one waited.
  bs_up_due "$bs_up_dir/$cli.checked" || exit 0
  stamp=1
  log="$bs_up_dir/$cli.log"
  : > "$log" 2>/dev/null || log=/dev/null
  cur=$(bs_up_ver "$exe")
  printf 'BoosterAI: checking for a newer %s %s... ' "$cli" "$cur"
  if [ "$cli" = aider ]; then
    what="aider --upgrade"
    set -- "$exe" --upgrade
  else
    # codex installed with npm: compare with the registry and install only a newer version. Everything else uses the
    # CLI's own updater, which checks first (claude update also handles package-manager installs).
    root=
    [ "$cli" != codex ] || ! command -v npm >/dev/null 2>&1 || root=$(timeout -k "$bs_up_kill" 10 npm root -g 2>/dev/null </dev/null) || root=
    if [ -n "$root" ] && [[ $(readlink -f "$exe") == "$root"/* ]]; then
      latest=$(timeout -k "$bs_up_kill" "$bs_up_net" npm view @openai/codex version 2>>"$log" </dev/null)
      rc=$?
      if [ $rc != 0 ] || [ -z "$latest" ]; then echo "skipped: npm view @openai/codex failed ($(bs_up_why $rc "$log"))"; exit 0; fi
      if [ -n "$cur" ] && [ "$(printf '%s\n%s\n' "$cur" "$latest" | sort -V | tail -n 1)" = "$cur" ]; then echo "up to date"; exit 0; fi
      what="npm install -g @openai/codex@$latest"
      set -- npm install -g "@openai/codex@$latest"
    else
      what="$cli update"
      set -- "$exe" update
    fi
  fi
  timeout -k "$bs_up_kill" "$bs_up_limit" "$@" </dev/null >>"$log" 2>&1 &
  pid=$!
  wait "$pid"
  rc=$?
  pid=
  if [ $rc != 0 ]; then echo "skipped: $what failed ($(bs_up_why $rc "$log"))"; exit 0; fi
  new=$(bs_up_ver "$(type -P "$cli" || echo "$exe")")
  if [ "$new" != "$cur" ]; then echo "updated to $new"; else echo "up to date"; fi
)
# bs_stream <cli> <args>: run a CLI that emits stream-json (claude, agy), show it as readable
# progress, and return the CLI's own exit code (not the formatter's). The CLI is an argument
# here, so bash does not expand the user's alias for it (agy='agy --dangerously-skip-permissions'):
# apply it explicitly, as a typed command would.
# bs_uptime: whole seconds since boot from /proc/uptime, a clock that wall-clock steps do not move (bash's SECONDS follows the
# wall clock, which WSL steps by seconds, #278, #280). bs_dur <t0>: whole seconds since bs_uptime was t0, never negative.
bs_uptime() { local u _; read -r u _ 2>/dev/null </proc/uptime && echo "${u%.*}" || echo "$SECONDS"; }
bs_dur() { local d=$(($(bs_uptime) - $1)); [ "$d" -lt 0 ] && d=0; echo "$d"; }
bs_stream() {
  bs_refresh_aliases "$1"
  if bs_alias_of "$1"; then eval "set -- $bs_alias_of"' "${@:2}"'; fi
  local t0 rc
  t0=$(bs_uptime)
  # The group runs in this shell (rc stays set). bs_fg: see there.
  { bs_fg bs_pipe "$@"; rc=$?; echo "== exit $rc, total $(bs_dur "$t0") s"; }
  return "$rc"; }
bs_pipe() { "$@" | bs_fmt; return "${PIPESTATUS[0]}"; }
bs_fmt() {
  if command -v python3 >/dev/null 2>&1; then
    BS_LOG="$bs_log" BS_TIMING="$bs_timing" PYTHONIOENCODING=utf-8 python3 -u -c 'import sys, json, os, time, base64, shutil
last = ""
watching = False
def cols():
    for fd in (1, 2):
        try:
            return os.get_terminal_size(fd).columns
        except OSError:
            pass
    return shutil.get_terminal_size((110, 24)).columns
def one(v, n=None):
    # Up to three lines of the current terminal width, so a wider window or a smaller zoom shows more.
    n = n or max(110, 3 * cols() - 4)
    s = " ".join(str(v).split())
    return s if len(s) <= n else s[:n - 1] + "..."
def args(d):
    if not isinstance(d, dict) or not d:
        return ""
    for k in ("command", "file_path", "path", "pattern", "url", "query", "description", "prompt", "skill"):
        if k in d:
            return one(d[k])
    return one(next(iter(d.values())))
def ev(s):
    # Wall-clock epoch-ms, like every log line: BoosterAI compares them across processes (#280).
    try:
        with open(os.environ["BS_LOG"], "a") as f:
            f.write("%d %s\n" % (time.time() * 1000, s))
    except (KeyError, OSError):
        pass
def alive():
    # Output after a finished turn: the CLI works again (BoosterAI shows Running instead of Watching).
    global watching
    if watching:
        watching = False
        ev("turn-start")
    try:
        os.utime(os.environ["BS_TIMING"], None)
    except (KeyError, OSError):
        pass
def say(s):
    print(s, flush=True)
    alive()
def turn_end(s):
    # The CLI may live on (claude -p waits for background tasks): BoosterAI shows Watching until it writes again or exits.
    global watching
    say(s)
    watching = True
    ev("turn-done")
def denied(cli, cmd):
    # BoosterAI reads this from the tab log and offers an allow-rule (AgyPermissions).
    say("  ! denied without asking: " + one(cmd or "?", 4000))
    ev("denied cli=%s cmd=%s" % (cli, base64.b64encode(cmd.encode()).decode()))
for line in sys.stdin:
    try:
        e = json.loads(line)
    except ValueError:
        sys.stdout.write(line)
        sys.stdout.flush()
        try:
            os.utime(os.environ["BS_TIMING"], None)
        except (KeyError, OSError):
            pass
        continue
    if not isinstance(e, dict):
        continue
    t = e.get("type")
    if t == "assistant":
        for c in (e.get("message") or {}).get("content") or []:
            if c.get("type") == "text" and c.get("text", "").strip():
                say(c["text"].strip())
            elif c.get("type") == "tool_use":
                say("> " + str(c.get("name")) + " " + args(c.get("input")))
    elif t == "user":
        c = (e.get("message") or {}).get("content")
        for r in c if isinstance(c, list) else []:
            if isinstance(r, dict) and r.get("is_error"):
                say("  ! " + one(r.get("content")))
    elif t == "result":
        turn_end("== " + ("turn error: " if e.get("is_error") else "turn done: ") + str(e.get("num_turns", "?")) + " turns, " + str(round((e.get("duration_ms") or 0) / 1000)) + " s")
    elif e.get("event") == "step_update":
        u = e.get("step_update") or {}
        if u.get("text_delta"):
            sys.stdout.write(u["text_delta"])
            sys.stdout.flush()
            alive()
        elif u.get("step_type") == "tool" and u.get("state") == "ACTIVE":
            i = u.get("tool_info") or {}
            p = i.get("parameters") or {}
            say("> " + str(i.get("name")) + " " + args(p))
            if i.get("name") == "run_command" and isinstance(p, dict):
                last = str(p.get("CommandLine", ""))
    elif e.get("event") == "result":
        r = e.get("result") or {}
        # A command agy could not ask about ends the turn, so it is the last one started.
        if any(isinstance(d, dict) and d.get("action") == "command" for d in r.get("denied_actions") or []):
            denied("agy", last)
        turn_end("== turn " + str(r.get("status", "done")).lower() + ", " + str(r.get("num_turns", "?")) + " turns")
'
  else
    # No python3: pull the text and tool names out of each JSON line with grep/sed.
    local l w=
    while IFS= read -r l; do
      case $l in
        '{'*) touch "$bs_timing" 2>/dev/null || true
          case $l in
            '{"type":"result"'*|'{"event":"result"'*) echo "== turn done"; bs_ev turn-done; w=1 ;;
            *) if [ -n "$w" ]; then w=; bs_ev turn-start; fi ;;
          esac
          printf '%s\n' "$l" | grep -oE '"(text|text_delta|name)":"([^"\\]|\\.)*"' | sed -e 's/^"[a-z_]*":"//' -e 's/"$//' -e 's/\\n/ /g' -e 's/\\"/"/g' ;;
        *) touch "$bs_timing" 2>/dev/null || true; printf '%s\n' "$l" ;;
      esac
    done
  fi
}

""" + AgentAliasRuntime.Script + TabLogo.Script;

    private int _next;

    public string Directory { get; }
    /// <summary>The Windows Terminal window all tabs and restarts of this session open in.</summary>
    public string WindowName { get; }

    /// <summary>A new session; <paramref name="live"/> (see Liveness) keeps old sessions whose tabs still run.</summary>
    public TabSession(string root, DateTime now, Func<int, long?>? live = null)
        : this(Path.Combine(root, now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)))
    {
        CleanUp(root, now, live);
        if (_defaultRoot is null && root == DefaultRoot) LegacyNames.RemoveOldLocalData(LegacyNames.OldLocalAppDir);
    }

    /// <summary>
    /// Opens a session directory, new or from an earlier BoosterAI run whose tabs still run; new tab ids follow
    /// the ones already there. The lib is rewritten for new tabs (running shells sourced theirs already).
    /// </summary>
    private TabSession(string directory)
    {
        Directory = directory;
        WindowName = "BoosterAI-" + Path.GetFileName(directory);
        System.IO.Directory.CreateDirectory(Directory);
        File.WriteAllText(Path.Combine(Directory, "tab-lib.sh"), Lib.Replace("\r\n", "\n"));
        try { File.WriteAllText(Path.Combine(Directory, ClaudeStatusLine.ScriptFile), ClaudeStatusLine.Script.Replace("\r\n", "\n") + "\n"); }
        catch (IOException) { /* no plan limits from this session's claude tabs */ }
        try { File.WriteAllText(Path.Combine(Directory, TabLogo.ScriptFile), TabLogo.Script.Replace("\r\n", "\n")); }
        catch (IOException) { /* restarts of older tabs show no logo */ }
        try { File.WriteAllText(Path.Combine(Directory, AgyStatusLine.ScriptFile), AgyStatusLine.Script.Replace("\r\n", "\n") + "\n"); }
        catch (IOException) { /* no plan limits from this session's agy tabs */ }
        // The status channel's agent side (#248); inert until a tab starts with TabStatusChannel on, also for a later restart.
        try { TabChannelAgent.Write(Directory, OperatingSystem.IsWindows() ? PathMapping.ToWslPath(Directory) : Directory); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the tabs' agents cannot report */ }
        _next = System.IO.Directory.GetFiles(Directory, "tab*.log")
            .Select(f => int.TryParse(Path.GetFileNameWithoutExtension(f)[3..], CultureInfo.InvariantCulture, out var n) ? n : 0)
            .DefaultIfEmpty(0).Max();
    }

    public static TabSession Open(string directory) => new(directory);

    /// <summary>
    /// The session window's tabs as BoosterAI last arranged or saw them (#254): own tab ids and null for tabs it does
    /// not own, left to right; see <see cref="TerminalOrder"/>. Empty for a new session or one from before #254.
    /// </summary>
    public IReadOnlyList<string?> WindowOrder
    {
        get
        {
            try { return TerminalOrder.Parse(File.ReadAllText(Path.Combine(Directory, "window-order"))); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return []; }
        }
        set
        {
            var path = Path.Combine(Directory, "window-order");
            var temporary = path + "." + Guid.NewGuid().ToString("N");
            try
            {
                File.WriteAllText(temporary, TerminalOrder.Format(value));
                File.Move(temporary, path, overwrite: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the next arrange starts from start order */ }
            finally { try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
        }
    }

    /// <summary>
    /// The paths the tab's shell uses for <paramref name="id"/>, with the flags its running CLI was started with (#291): read from
    /// <see cref="FlagsFile"/>, which <see cref="NewTrack"/> and every in-place restart write. A tab from a session before #291 has
    /// no such file; its status channel then counts as on when its agent has reported through it (tabN.events exists), and the
    /// other flags keep their defaults (no CLI update, no auto-clear pty, logo), which matter only for the next start or restart,
    /// and those take them from the settings again.
    /// </summary>
    public TabTrack Track(string id)
    {
        var dir = OperatingSystem.IsWindows() ? PathMapping.ToWslPath(Directory) : Directory;
        var track = new TabTrack(dir + "/tab-lib.sh", dir, id);
        string? text;
        try { text = File.ReadAllText(Path.Combine(Directory, FlagsFile(id))); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { text = null; }
        return text is not null && ParseFlags(text, track) is { } stored ? stored
            : track with { StatusChannel = File.Exists(Path.Combine(Directory, TabChannel.EventsFile(id))) };
    }

    /// <summary>The file with the flags tab <paramref name="id"/>'s CLI was last started with (#291), see <see cref="SaveFlags"/>.</summary>
    public static string FlagsFile(string id) => id + ".flags";

    /// <summary>
    /// Records the flags of <paramref name="track"/> as those its tab's CLI starts with now (#291), so a later BoosterAI that
    /// re-attaches to the running tab (<see cref="Track"/>) knows them, e.g. whether the status channel is on. One line,
    /// <c>update-clis=0 auto-clear=0 logo=1 status-channel=1</c>; a failed write leaves the inference of <see cref="Track"/>.
    /// </summary>
    public void SaveFlags(TabTrack track)
    {
        var path = Path.Combine(Directory, FlagsFile(track.Id));
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, FormatFlags(track));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* re-attach infers the flags */ }
        finally { try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    internal static string FormatFlags(TabTrack track)
    {
        static string Bit(bool on) => on ? "1" : "0";
        var headless = track.Headless is { } h ? $" headless={Bit(h)}" : "";
        return $"update-clis={Bit(track.UpdateClis)} auto-clear={Bit(track.AutoClear)} logo={Bit(track.Logo)} status-channel={Bit(track.StatusChannel)}{headless}\n";
    }

    /// <summary><paramref name="track"/> with the flags in <paramref name="text"/>; null when it holds none of them (corrupt or empty).</summary>
    internal static TabTrack? ParseFlags(string text, TabTrack track)
    {
        var values = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var part in text.Split([' ', '\n', '\r', '\t'], StringSplitOptions.RemoveEmptyEntries))
            if (part.Split('=', 2) is [var key, var value] && value is "0" or "1") values[key] = value == "1";
        if (values.Count == 0) return null;
        return track with
        {
            UpdateClis = values.GetValueOrDefault("update-clis", track.UpdateClis),
            AutoClear = values.GetValueOrDefault("auto-clear", track.AutoClear),
            Logo = values.GetValueOrDefault("logo", track.Logo),
            StatusChannel = values.GetValueOrDefault("status-channel", track.StatusChannel),
            Headless = values.TryGetValue("headless", out var headless) ? headless : track.Headless,
        };
    }

    /// <summary>
    /// The name tab <paramref name="id"/>'s shell sets as its title from now on (#281): tab-lib.sh's bs_title and the idle
    /// prompt read <c>tabN.title</c>, so a rename is not undone at the next CLI start or exit, prompt or in-place restart.
    /// Control characters are dropped, as in <see cref="TabTitles"/>.
    /// </summary>
    public void WriteTitle(string id, string name)
    {
        var path = Path.Combine(Directory, id + ".title");
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, new string(name.Where(c => !char.IsControl(c)).ToArray()));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* the status poll still restores the title */ }
        finally { try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    /// <summary>Remembers what tab <paramref name="id"/> was started with, so a later BoosterAI can find it again (FindRunning).</summary>
    public void SaveTab(string id, TabConfig tab)
    {
        // Written beside the target and renamed over it, so a crash never leaves a truncated tabN.tab.json
        // (the temporary name does not match the tab*.tab.json glob).
        var path = Path.Combine(Directory, id + ".tab.json");
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(tab, ConfigJsonContext.Default.TabConfig));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* not found again after a restart */ }
        finally { try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    /// <summary>A known tab from an earlier BoosterAI run, with liveness checked during discovery.</summary>
    public sealed record RunningTab(string SessionDirectory, string Id, TabConfig Tab, TabLog Log)
    {
        public bool ShellAlive { get; init; } = true;
    }

    /// <summary>
    /// The tabs under <paramref name="root"/> whose shell is still alive (same PID and start time, no "exit"),
    /// newest session first. With <paramref name="includeEnded"/>, also recover previously started ended tabs,
    /// after live tabs so a historical closed session cannot hide a running one. Nothing when liveness
    /// cannot be checked (<paramref name="live"/> null).
    /// </summary>
    public static List<RunningTab> FindRunning(string root, Func<int, long?>? live, bool includeEnded = false)
    {
        var found = new List<RunningTab>();
        if (live is null || !System.IO.Directory.Exists(root)) return found;
        string[] dirs;
        try { dirs = System.IO.Directory.GetDirectories(root).OrderByDescending(Path.GetFileName, StringComparer.Ordinal).ToArray(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return found; }
        foreach (var dir in dirs)
        {
            string[] metas;
            try { metas = System.IO.Directory.GetFiles(dir, "tab*.tab.json").Order(StringComparer.Ordinal).ToArray(); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { continue; }
            foreach (var meta in metas)
            {
                // One unreadable or corrupt tab must not hide the others.
                try
                {
                    var id = Path.GetFileName(meta)[..^".tab.json".Length];
                    var logPath = Path.Combine(dir, id + ".log");
                    if (!File.Exists(logPath)) continue;
                    var log = TabLog.Parse(File.ReadAllText(logPath));
                    var alive = IsAlive(log, live);
                    if (!alive && (!includeEnded || log.Pid is null || log.StartTime is null)) continue;
                    if (JsonSerializer.Deserialize(File.ReadAllText(meta), ConfigJsonContext.Default.TabConfig) is { } tab)
                        found.Add(new RunningTab(dir, id, tab, log) { ShellAlive = alive });
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
            }
        }
        return found.OrderByDescending(tab => tab.ShellAlive).ToList();
    }

    internal static bool IsAlive(TabLog log, Func<int, long?> live) =>
        log is { Pid: { } pid, Exited: false, StartTime: { } start } && live(pid) == start;

    /// <summary>Where sessions live; the test assembly points it at a temporary folder, away from the real tabs.</summary>
    public static string DefaultRoot
    {
        get => _defaultRoot ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.Create), "BoosterAI", "sessions");
        internal set => _defaultRoot = value;
    }

    private static string? _defaultRoot;

    /// <summary>
    /// A new log id and the paths the tab's shell uses; null when the path cannot go into a tab script.
    /// Also writes the claude settings whose hooks log busy (prompt sent) and idle (turn done).
    /// </summary>
    public TabTrack? NewTrack(bool updateClis = false, bool autoClear = false, bool logo = true, bool statusChannel = false, bool? headless = null)
    {
        var dir = OperatingSystem.IsWindows() ? PathMapping.ToWslPath(Directory) : Directory;
        if (dir.IndexOfAny([';', '\n', '\r']) >= 0) return null;
        var track = new TabTrack(dir + "/tab-lib.sh", dir, "tab" + Interlocked.Increment(ref _next), updateClis, autoClear, logo, statusChannel, headless);
        WriteSettings(track.Id, dir, onlyMissing: false, statusChannel);
        SaveFlags(track);
        return track;
    }

    /// <summary>
    /// Writes the per-tab settings files that the launch command's --settings names. With <paramref name="onlyMissing"/>, only
    /// files that do not exist yet: a tab adopted from a session that an older BoosterAI started (before #206) has no
    /// tabN.agy.json, and agy refuses to start when its --settings file is missing (#212).
    /// </summary>
    /// <remarks><paramref name="statusChannel"/> adds the status reminder hook (#288); a missing file written for an in-place restart
    /// goes without it, as that tab's track does not say whether its channel is on.</remarks>
    private void WriteSettings(string id, string dir, bool onlyMissing, bool statusChannel = false)
    {
        void Write(string name, string content)
        {
            var path = Path.Combine(Directory, id + name);
            if (!onlyMissing || !File.Exists(path)) File.WriteAllText(path, content);
        }
        // With BoosterAI's status line (#199); tab-lib.sh puts the plain file in its place when the tab's Linux has no python3,
        // so a status line the user configured is never replaced by one that cannot run.
        try
        {
            Write(".claude.json", HooksJson($"{dir}/{id}.log", ClaudeStatusLine.Command(dir), statusChannel));
            Write(".claude-plain.json", HooksJson($"{dir}/{id}.log", statusReminder: statusChannel));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* no hooks: the tab's activity stays unknown */ }
        // AGY status line (#206) and tab status channel MCP permission (#408): stack_with_default keeps AGY's built-in status
        // line when the user has none of their own; tab-lib.sh swaps in the replace copy when the user configured a replacing
        // statusLine, merges the user's own permissions from settings.json when the channel is on, or uses the empty plain copy without python3.
        try
        {
            Write(".agy.json", AgySettingsJson(AgyStatusLine.Command(dir), stackWithDefault: true, allowChannelMcp: statusChannel));
            Write(".agy-replace.json", AgySettingsJson(AgyStatusLine.Command(dir), stackWithDefault: false, allowChannelMcp: statusChannel));
            Write(".agy-plain.json", AgySettingsJson());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { /* no quota snapshot from this agy tab */ }
    }

    /// <summary>Whether tab <paramref name="id"/> has BoosterAI's agy settings, i.e. an agy started in it gets the status line (#212).</summary>
    public bool HasAgySettings(string id) => File.Exists(Path.Combine(Directory, id + ".agy.json"));

    /// <summary>The AGY session settings file (#206, #408): BoosterAI's statusLine command, plus the channel MCP allow-rule when on (or empty when plain).</summary>
    public static string AgySettingsJson(string? statusLine = null, bool stackWithDefault = true, bool allowChannelMcp = false)
    {
        if (statusLine is null) return "{}";
        var line = CommandHook(statusLine);
        if (stackWithDefault) line["stack_with_default"] = true;
        var settings = new JsonObject { ["statusLine"] = line };
        if (allowChannelMcp)
            settings["permissions"] = new JsonObject { ["allow"] = new JsonArray(TabChannelAgent.AgyMcpAllowRule) };
        return settings.ToJsonString();
    }

    private static JsonObject CommandHook(string command) => new() { ["type"] = "command", ["command"] = command };

    /// <summary>
    /// The claude settings of a tab: the activity hooks, and with <paramref name="statusLine"/> BoosterAI's status line command
    /// (<see cref="ClaudeStatusLine"/>), which saves the plan limits and then runs the user's own status line. With
    /// <paramref name="statusReminder"/> (the tab status channel on, #288) a PostToolUse hook reminds a silent agent to report.
    /// A permission prompt logs "approval" and its answer "resumed" (#295, TabLog.ApprovalAt).
    /// </summary>
    /// <summary>
    /// The shell's wall-clock epoch-ms for a hook's log line (#280): GNU date's %3N. macOS's BSD date has no %N (#635), so a
    /// macOS BoosterAI writes perl's Time::HiRes there, else whole seconds. Windows writes hooks for WSL: GNU.
    /// </summary>
    internal static string NowMsCommand(bool macOS) =>
        macOS ? "$(perl -MTime::HiRes=time -e 'printf q(%d), time*1000' 2>/dev/null || date +%s000)" : "$(date +%s%3N)";

    /// <summary>base64 on one line: GNU's -w0; macOS's base64 has no -w (#635), so its line breaks are removed.</summary>
    internal static string Base64LineCommand(bool macOS) => macOS ? "base64 | tr -d '\\n'" : "base64 -w0";

    internal static string NowMs => NowMsCommand(OperatingSystem.IsMacOS());
    private static string Base64Line => Base64LineCommand(OperatingSystem.IsMacOS());

    public static string HooksJson(string log, string? statusLine = null, bool statusReminder = false)
    {
        var to = "'" + log.Replace("'", "'\\''") + "'";
        // The open permission prompt's flag file (#295): set by the Notification hook, so the hooks after every tool call only
        // log "resumed" when a prompt was reported, instead of one log line per tool call.
        var flag = "'" + (log.EndsWith(".log", StringComparison.Ordinal) ? log[..^4] : log).Replace("'", "'\\''") + ".approval'";
        var hint = "'" + (log.EndsWith(".log", StringComparison.Ordinal) ? log[..^4] : log).Replace("'", "'\\''") + ".transcript'";
        static JsonArray Hook(string command, string? matcher = null)
        {
            var group = new JsonObject();
            if (matcher is not null) group["matcher"] = matcher;
            group["hooks"] = new JsonArray(CommandHook(command));
            return new JsonArray(group);
        }
        // #233: logging is only a hint. A log that cannot be written (e.g. /mnt/c failing with an I/O error) must not print or
        // fail: Claude feeds a Stop hook's error back to the agent, which then starts turn after turn.
        // The hooks date their lines with the wall clock (date +%s%3N), like every tab log line: BoosterAI and bs_pty compare
        // these times across processes, which no monotonic clock spans (#280).
        var resumed = $"if [ -e {flag} ]; then {{ rm -f {flag}; printf '%s resumed\\n' \"{NowMs}\" >> {to}; }} 2>/dev/null; fi; exit 0";
        var hooks = new JsonObject
        {
            // UserPromptSubmit also fires for the turns that task notifications and wakeups start, without anyone typing.
            ["UserPromptSubmit"] = Hook($"{{ rm -f {flag}; printf '%s busy\\n' \"{NowMs}\" >> {to}; }} 2>/dev/null; exit 0"),
            // Stop comes when the main turn ends, also while background agents, background commands, Monitor or a
            // scheduled wakeup/loop still run and will start the next turn (#71). Parse JSON with python3 when available
            // so completed/stopped background tasks never keep the tab stuck in "waiting" (#421); fall back to grep without python3.
            ["Stop"] = Hook("rm -f " + flag + " 2>/dev/null; "
                + "if command -v python3 >/dev/null 2>&1; then "
                + "e=$(python3 -c 'import json,sys\n"
                + "try:\n d=json.load(sys.stdin)\nexcept Exception:\n d={}\n"
                + "done={\"completed\",\"done\",\"failed\",\"error\",\"stopped\",\"killed\",\"canceled\",\"cancelled\"}\n"
                + "def live(xs):\n return any(not(isinstance(x,dict) and str(x.get(\"status\",x.get(\"state\",\"\"))).lower() in done) for x in (xs or []))\n"
                + "print(\"waiting\" if isinstance(d,dict) and (live(d.get(\"background_tasks\")) or live(d.get(\"session_crons\"))) else \"idle\")' 2>/dev/null); [ -n \"$e\" ] || e=idle; "
                + "else if grep -Eq '\"(background_tasks|session_crons)\" *: *\\[ *[^] ]'; then e=waiting; else e=idle; fi; fi; "
                + $"{{ printf '%s %s\\n' \"{NowMs}\" \"$e\" >> {to}; }} 2>/dev/null; exit 0"),
            // A session that starts, resumes or is cleared has no turn yet (#315, #421). Not compact: that can come in the middle of a turn.
            // Logs "ready source=clear" on /clear so an interrupted or waiting session always resets to Idle, while startup/resume still
            // yields to a start prompt's busy. Also keeps the session's transcript path (tabN.transcript) for context handover (#375).
            ["SessionStart"] = Hook($"{{ bs_in=$(cat 2>/dev/null); case \"$bs_in\" in *'\"source\"'*:*'\"clear\"'*) bs_ev='ready source=clear' ;; *) bs_ev=ready ;; esac; printf '%s %s\\n' \"{NowMs}\" \"$bs_ev\" >> {to}; printf '%s\\n' \"$bs_in\" | sed -n 's/.*\"transcript_path\" *: *\"\\([^\"]*\\)\".*/\\1/p' | head -n 1 > {hint}; }} 2>/dev/null; exit 0", "startup|resume|clear"),
            // A permission prompt waits for the user (#295); only that notification type, not idle_prompt and the others. Claude
            // Code reports it a few seconds after the prompt shows. The hook input (JSON with the prompt's message) goes along as base64.
            ["Notification"] = Hook($"{{ : > {flag}; printf '%s approval msg=%s\\n' \"{NowMs}\" \"$(head -c 16384 | {Base64Line})\" >> {to}; }} 2>/dev/null; exit 0", "permission_prompt"),
            // The prompt was answered: the tool ran (or failed), or the user (or auto mode) denied it.
            ["PostToolUseFailure"] = Hook(resumed),
            ["PermissionDenied"] = Hook(resumed),
        };
        // After every tool call: the reminder script prints additionalContext at most once per threshold (TabChannelAgent.ReminderScript).
        var resumeHook = CommandHook(resumed);
        var postToolUse = statusReminder
            ? new JsonArray(CommandHook(TabChannelAgent.ReminderHookCommand), resumeHook)
            : new JsonArray(resumeHook);
        hooks["PostToolUse"] = new JsonArray(new JsonObject { ["hooks"] = postToolUse });
        var settings = new JsonObject { ["hooks"] = hooks };
        if (statusLine is not null) settings["statusLine"] = CommandHook(statusLine);
        return settings.ToJsonString();
    }

    /// <summary>Queues <paramref name="script"/> for the tab's bs_next (an in-place restart).</summary>
    public void QueueNext(string id, string script)
    {
        // The restarted CLI's --settings file must exist, also for a tab adopted from an older BoosterAI's session (#212).
        WriteSettings(id, OperatingSystem.IsWindows() ? PathMapping.ToWslPath(Directory) : Directory, onlyMissing: true);
        var path = Path.Combine(Directory, id + ".next");
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, script.Replace("\r\n", "\n") + "\n");
            File.Move(temporary, path, overwrite: true);
        }
        finally { File.Delete(temporary); }
    }

    /// <summary>
    /// Asks the tab's bs_pty to type <paramref name="text"/> into its CLI (within about a second), unless a key was pressed
    /// in the tab after <paramref name="sinceMs"/> (epoch-ms). The tab logs input-sent or input-skipped.
    /// </summary>
    public void RequestInput(string id, long sinceMs, string text)
    {
        var path = Path.Combine(Directory, id + ".input");
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temporary, sinceMs.ToString(CultureInfo.InvariantCulture) + " " + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(text)) + "\n");
            try { File.Move(temporary, path, overwrite: false); }
            catch (IOException) when (File.Exists(path)) { }
        }
        finally { File.Delete(temporary); }
    }

    /// <summary>Atomically reserves the input slot; another request (including auto-clear) is never overwritten.</summary>
    public bool TryRequestInput(string id, long sinceMs, string text, TabLog expected, string kind)
    {
        var path = Path.Combine(Directory, id + ".input");
        var temporary = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            // created (our wall clock) is only read by the bs_pty of tabs started before #280; a current one times the
            // request's age itself, since our clock and the tab's can be seconds apart (#278, #280).
            File.WriteAllText(temporary, new JsonObject
            {
                ["since"] = sinceMs,
                ["text"] = text,
                ["idle"] = expected.IdleAt,
                ["busy"] = expected.BusyAt,
                ["ready"] = expected.InputReadyAt,
                ["created"] = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                ["kind"] = kind,
            }.ToJsonString());
            try { File.Move(temporary, path, overwrite: false); return true; }
            catch (IOException) when (File.Exists(path)) { return false; }
        }
        finally { File.Delete(temporary); }
    }

    /// <summary>
    /// The mirror channel of tab <paramref name="id"/> (#366), or null when the tab has none: its CLI does not run under bs_pty, the
    /// tab-lib.sh that started it predates the mirror or speaks another protocol, the mirror was turned off, or the CLI exited.
    /// </summary>
    public TabMirror? Mirror(string id) =>
        ReadMirror(id).Mirror;

    internal (TabMirror? Mirror, TabLog? Log) ReadMirror(string id)
    {
        var log = ReadLog(id);
        var mirror = log is { MirrorProtocol: TabMirror.Protocol, CliExit: null, Exited: false } ? new TabMirror(Directory, id) : null;
        return (mirror, log);
    }

    public void CancelNext(string id) => File.Delete(Path.Combine(Directory, id + ".next"));
    /// <summary>A restart is queued for the tab's bs_next and not taken yet (#364).</summary>
    public bool HasNext(string id) => File.Exists(Path.Combine(Directory, id + ".next"));

    public TabLog? ReadLog(string id)
    {
        try { return ReadLogState(id)?.Log; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>A tab log as parsed (#495), with what <see cref="ReadChannel"/> needs from it.</summary>
    internal sealed record LogState(TabLog Log, long? LastCliStart, long? LastCliStartEvents);

    /// <summary>
    /// The parse of one tab log (#495): the complete lines folded so far (up to <see cref="Offset"/> bytes), the file's first bytes
    /// to notice a replaced file, and the last answer with the length and write time it was read at.
    /// </summary>
    private sealed class LogCache
    {
        public readonly Lock Gate = new();
        public long Length = -1;
        public DateTime WriteTime;
        public long Offset;
        public byte[] Head = [];
        public TabLogFold Fold = new();
        public LogState? Answer;

        public void Reset()
        {
            Length = -1;
            Offset = 0;
            Head = [];
            Fold = new();
            Answer = null;
        }
    }

    private const int LogHeadBytes = 256;
    private const int MaxCachedLogs = 256;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, LogCache> _logs = new(StringComparer.Ordinal);
    private int _logReads;
    /// <summary>How many times a tab log's bytes were read (#495); tests count it.</summary>
    internal int LogReads => Volatile.Read(ref _logReads);

    /// <summary>
    /// Reads tab <paramref name="id"/>'s log, or null when there is none (#495). A log of the same length and write time as at the
    /// last read is not read again, and appended lines are parsed on top of the earlier ones: the answer is the same as
    /// <see cref="TabLog.Parse"/> of the whole file. A shorter file or one whose first bytes changed (replaced) is read from the
    /// start. Shared by the status poll, the channel read and the terminal view, from any thread.
    /// </summary>
    internal LogState? ReadLogState(string id)
    {
        var path = Path.Combine(Directory, id + ".log");
        var info = new FileInfo(path);
        if (!info.Exists)
        {
            _logs.TryRemove(id, out _);
            return null;
        }
        if (_logs.Count >= MaxCachedLogs && !_logs.ContainsKey(id)) _logs.Clear();
        var cache = _logs.GetOrAdd(id, _ => new LogCache());
        lock (cache.Gate)
        {
            if (cache.Answer is { } known && info.Length == cache.Length && info.LastWriteTimeUtc == cache.WriteTime) return known;
            try
            {
                cache.Answer = ReadAppended(cache, path);
                cache.Length = info.Length;
                cache.WriteTime = info.LastWriteTimeUtc;
                return cache.Answer;
            }
            catch
            {
                cache.Reset();
                throw;
            }
        }
    }

    private LogState ReadAppended(LogCache cache, string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Interlocked.Increment(ref _logReads);
        var length = stream.Length;
        if (cache.Offset > 0 && (length < cache.Offset || !StartsWith(stream, cache.Head))) cache.Reset();
        var from = cache.Offset;
        stream.Position = from;
        var bytes = new byte[length - from];
        stream.ReadExactly(bytes);
        var data = bytes.AsSpan();
        if (from == 0)
        {
            cache.Head = data[..(int)Math.Min(LogHeadBytes, data.Length)].ToArray();
            // File.ReadAllText, which the full parse used, drops a UTF-8 byte order mark.
            if (data.StartsWith((ReadOnlySpan<byte>)[0xEF, 0xBB, 0xBF]))
            {
                data = data[3..];
                cache.Offset = 3;
            }
        }
        else if (cache.Head.Length < LogHeadBytes && length > cache.Head.Length)
        {
            // The head grows with a short file, so a replaced file is still noticed by its first line.
            stream.Position = 0;
            var head = new byte[(int)Math.Min(LogHeadBytes, length)];
            stream.ReadExactly(head);
            cache.Head = head;
        }
        // Only complete lines join the fold: a partial last line is parsed into this answer only and read again next time.
        var complete = data.LastIndexOf((byte)'\n') + 1;
        foreach (var line in System.Text.Encoding.UTF8.GetString(data[..complete]).Split('\n')) cache.Fold.Feed(line);
        cache.Offset += complete;
        var fold = cache.Fold;
        if (complete < data.Length)
        {
            fold = fold.Clone();
            fold.Feed(System.Text.Encoding.UTF8.GetString(data[complete..]));
        }
        return new LogState(fold.Build(), fold.LastCliStart, fold.LastCliStartEvents);
    }

    private static bool StartsWith(FileStream stream, byte[] head)
    {
        if (head.Length == 0) return true;
        stream.Position = 0;
        var now = new byte[head.Length];
        stream.ReadExactly(now);
        return now.AsSpan().SequenceEqual(head);
    }

    private readonly record struct ChannelStamp(long Length, DateTime WriteTime, DateTime AnswersTime, long? Start, long? Offset);
    private sealed record ChannelCache(ChannelStamp Stamp, TabChannelState State);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, ChannelCache> _channels = new(StringComparer.Ordinal);
    private int _channelReads;
    internal int ChannelReads => Volatile.Read(ref _channelReads);

    /// <summary>
    /// What tab <paramref name="id"/>'s agent reported in tabN.events since the latest cli-start in its log (#247), with
    /// the answers in tabN.answers/. Empty when there is no events file (the channel is off or unused) or it cannot be read.
    /// </summary>
    public TabChannelState ReadChannel(string id) => ReadChannel(id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    internal TabChannelState ReadChannel(string id, long nowMs)
    {
        try
        {
            var events = new FileInfo(Path.Combine(Directory, TabChannel.EventsFile(id)));
            if (!events.Exists)
            {
                _channels.TryRemove(id, out _);
                return TabChannelState.Empty;
            }
            var log = ReadLogState(id);
            var answers = Path.Combine(Directory, TabChannel.AnswersDirectory(id));
            // Answers are published by rename. An in-place restart can move the CLI boundary without changing either file.
            var stamp = new ChannelStamp(events.Length, events.LastWriteTimeUtc, System.IO.Directory.GetLastWriteTimeUtc(answers),
                log?.LastCliStart, log?.LastCliStartEvents);
            if (_channels.TryGetValue(id, out var cached) && cached.Stamp == stamp)
                return cached.State.AtTime(nowMs);

            // Prefer the byte offset (#288) over the wall clock. Older logs and replaced, shorter files need the time fallback.
            Interlocked.Increment(ref _channelReads);
            var useOffset = stamp.Offset is { } offset && stamp.Length >= offset;
            var text = TabChannel.ReadTail(events.FullName, from: useOffset ? stamp.Offset.GetValueOrDefault() : 0);
            var retry = false;
            TabAnswer? Answer(string question)
            {
                var path = Path.Combine(answers, question);
                var answer = TabChannel.ReadAnswer(path);
                // A temporarily locked file can become readable without changing the directory timestamp.
                if (answer is null && File.Exists(path)) retry = true;
                return answer;
            }
            var state = TabChannel.Parse(text, useOffset ? null : stamp.Start, Answer);
            if (!retry)
            {
                if (cached is null && _channels.Count >= MaxCachedLogs) _channels.Clear();
                _channels[id] = new(stamp, state);
            }
            return state.AtTime(nowMs);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return TabChannelState.Empty; }
    }

    /// <summary>
    /// Answers the open question <paramref name="questionId"/> of tab <paramref name="id"/> (#247): once, atomically
    /// (TabChannel.WriteAnswer). A question that is not open since the latest cli-start is unknown or already answered.
    /// </summary>
    public AnswerResult Answer(string id, string questionId, string text) => Answer(id, questionId, text, null, out _);

    internal AnswerResult Answer(string id, string questionId, string text, long? questionAt, out long answerAt)
    {
        answerAt = 0;
        var state = ReadChannel(id);
        if (state.Answered.Any(a => a.Question.Id == questionId)) return AnswerResult.AlreadyAnswered;
        // An id can be reused between the last poll and the click. A stale panel cannot answer its replacement.
        if (state.Open.FirstOrDefault(q => q.Id == questionId) is not { } question
            || questionAt is { } expected && question.At != expected) return AnswerResult.UnknownQuestion;
        answerAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var result = TabChannel.WriteAnswer(Path.Combine(Directory, TabChannel.AnswersDirectory(id)), question, text, answerAt);
        // Two local answers can share the same directory timestamp on a coarse filesystem.
        if (result == AnswerResult.Answered) _channels.TryRemove(id, out _);
        return result;
    }

    /// <summary>
    /// Leaves a notice for tab <paramref name="id"/>'s agent (#275, TabChannel.WriteNotice); its MCP server adds it to the
    /// result of the agent's next boosterai_status or boosterai_ask call and then records a "notice-read" event.
    /// </summary>
    public bool SendNotice(string id, string noticeId, string text) =>
        TabChannel.WriteNotice(Path.Combine(Directory, TabChannel.NoticeFile(id)), noticeId, text, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

    /// <summary>Whether a notice still waits for tab <paramref name="id"/>'s agent.</summary>
    internal bool HasNotice(string id) => File.Exists(Path.Combine(Directory, TabChannel.NoticeFile(id)));

    /// <summary>Uses explicit CLI hooks when available, otherwise the last terminal output time.</summary>
    public Activity ReadActivity(string id, TabLog? log, DateTime nowUtc)
    {
        if (log is null) return Activity.Unknown;
        var lastOutput = LastOutput(id);
        if (log.Activity != Activity.Unknown)
        {
            // #421: a Claude turn interrupted with Esc/Ctrl+C or stopped by a quota limit logs no Stop hook, leaving
            // "busy" stuck indefinitely. Fall back to Idle once output has stayed silent past BusySilentTimeout
            // (never while waiting for background work or an approval prompt).
            if (log.Activity == Activity.Busy && !log.IsWaiting && log.ApprovalAt is null
                && lastOutput is { } silentSince && nowUtc - silentSince >= TabStatus.BusySilentTimeout)
                return Activity.Idle;
            return log.Activity;
        }
        if (log.WatchingSince is not null && log.CliExit is null) return Activity.Watching;
        return lastOutput is { } last
            ? nowUtc - last < TabStatus.OutputIdleTimeout ? Activity.Busy : Activity.Idle
            : Activity.Unknown;
    }

    /// <summary>
    /// When the tab's CLI last wrote to its terminal: the time util-linux script last appended to tabN.timing (it flushes
    /// every write; bs_cli empties it when a CLI starts). Null: not recorded (no script) or unreadable.
    /// </summary>
    public DateTime? LastOutput(string id)
    {
        try
        {
            var timing = Path.Combine(Directory, id + ".timing");
            return File.Exists(timing) ? File.GetLastWriteTimeUtc(timing) : null;
        }
        catch (IOException) { return null; }
        catch (UnauthorizedAccessException) { return null; }
    }

    /// <summary>Old sessions are only logs; keep two days, and longer while one of their tabs still runs.</summary>
    internal static void CleanUp(string root, DateTime now, Func<int, long?>? live)
    {
        DirectoryInfo[] dirs;
        try { dirs = new DirectoryInfo(root).GetDirectories(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return; }
        foreach (var d in dirs)
        {
            // One directory that cannot be read or deleted must not keep the others.
            try { if (d.CreationTime < now.AddDays(-2) && !HasLiveTab(d.FullName, live)) d.Delete(recursive: true); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
    }

    private static bool HasLiveTab(string dir, Func<int, long?>? live) =>
        live is not null && System.IO.Directory.GetFiles(dir, "tab*.log").Any(f => IsAlive(TabLog.Parse(File.ReadAllText(f)), live));

    /// <summary>
    /// Start time of a live process in the tab's Linux, or null when there is none. Returns
    /// null as a whole when /proc cannot be read at all (then liveness is not judged). On macOS (#635), which has no /proc,
    /// the start time comes from libproc (<see cref="MacProcess"/>) in epoch seconds, as the tab log's starttime there.
    /// </summary>
    public static Func<int, long?>? Liveness(string wslDistro) => Liveness(ProcSnapshot.Root(wslDistro), ProcFiles.Real);

    /// <summary>As <see cref="Liveness(string)"/>, reading <paramref name="proc"/> through <paramref name="files"/> (#683: tests count the reads).</summary>
    internal static Func<int, long?>? Liveness(string proc, ProcFiles files)
    {
        if (OperatingSystem.IsMacOS()) return MacProcess.StartTime;
        try { if (!files.Exists(Path.Combine(proc, "1", "stat"))) return null; }
        catch (Exception) { return null; }
        return pid =>
        {
            try { return TabStatus.ParseProcStartTime(files.ReadAllText(Path.Combine(proc, pid.ToString(CultureInfo.InvariantCulture), "stat"))); }
            catch (Exception) { return null; }
        };
    }
}
