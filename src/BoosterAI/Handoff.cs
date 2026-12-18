using System.Globalization;

namespace BoosterAI;

/// <summary>
/// The context handover when a running tab changes agent (#375): a short digest of what the previous agent was doing, written
/// to the session directory as tabN.handoff.md and named in the new agent's first prompt. No extra model call: it is built from
/// the previous CLI's own session transcript (claude, codex), the tab status channel and the project's git state.
/// <para>
/// Where: a step of the in-place restart (<see cref="Launcher.RestartScript"/>, run by tab-lib.sh's bs_next) in the tab's own
/// shell, after the old CLI has stopped and before the new one starts. The transcripts and git live in the tab's Linux (WSL on
/// Windows), the old account's variable (CLAUDE_CONFIG_DIR, CODEX_HOME) is still exported there, and the shell's environment is
/// what the redaction covers; the session directory is shared with BoosterAI, which only checks whether the file came. It never
/// blocks the restart: any failure leaves no file, and the CLI then starts with the prompt it would have had without a handover.
/// </para>
/// </summary>
public static class Handoff
{
    /// <summary>The setting (AppConfig.ContextHandoff): ask on a manual change, always, or never.</summary>
    public const string Ask = "ask", Always = "always", Never = "never";
    public static readonly string[] Modes = [Ask, Always, Never];

    /// <summary>An unknown or missing value reads as <see cref="Ask"/>, the default.</summary>
    public static string Normalize(string? mode) => mode is Always or Never ? mode : Ask;

    /// <summary>Whether a restart hands over when nobody answered a question: Ask counts as Always (automatic switch, Restart all).</summary>
    public static bool Default(string? mode) => Normalize(mode) != Never;

    /// <summary>The digest script in the session directory, run with python3 by <see cref="Step"/>.</summary>
    public const string ScriptFile = "handoff.py";

    /// <summary>The upper size of the digest in bytes (about 24 kB).</summary>
    public const int MaxBytes = 24000;

    public static string FileName(string id) => id + ".handoff.md";

    /// <summary>The file the SessionStart hook of an interactive claude tab writes its transcript path to (see TabSession.HooksJson).</summary>
    public static string TranscriptHintFile(string id) => id + ".transcript";

    /// <summary>
    /// Whether a restart from <paramref name="from"/> to <paramref name="to"/> can hand over: an AI CLI ran, an AI CLI comes, the
    /// directory stays, and the new tab is interactive (a Run once tab keeps its command, which a first prompt would replace).
    /// The caller checks that the conversation is not kept (a model change on claude or codex resumes it instead).
    /// </summary>
    public static bool Applies(TabConfig? from, TabConfig to) =>
        from is { Script: null } && to.Script is null
        && from.Llm != Catalog.ShellOnly && to.Llm != Catalog.ShellOnly
        && !StartCommands.RunsOnce(to)
        && PathMapping.ToWslPath(from.Directory) == PathMapping.ToWslPath(to.Directory);

    /// <summary>"claude · claude-opus-5-5", or the agent alone with its standard model.</summary>
    public static string Label(TabConfig tab) => tab.Model == Catalog.StandardModel ? tab.Llm : tab.Llm + " · " + tab.Model;

    /// <summary>Label with optional account name when the agent has multiple accounts (#414), e.g. "claude (Work) · claude-fable-5-2".</summary>
    public static string Label(TabConfig tab, string? accountName)
    {
        var agent = string.IsNullOrWhiteSpace(accountName) ? tab.Llm : $"{tab.Llm} ({Sanitize(accountName.Trim())})";
        return tab.Model == Catalog.StandardModel ? agent : agent + " · " + tab.Model;
    }

    /// <summary>Optional switch details for <see cref="For"/> (#414): account names, plan limits and estimated fresh context tokens.</summary>
    public sealed record SwitchContext(
        string? FromAccount = null,
        string? ToAccount = null,
        AccountLimits? FromLimits = null,
        AccountLimits? ToLimits = null,
        int? ToContextTokens = null,
        DateTimeOffset? Now = null);

    private static string Sanitize(string text) => text.Replace(';', ',').Replace('"', '\'').Replace('\r', ' ').Replace('\n', ' ').Trim();

    private static string FormatPct(double value) => Math.Round(value, 0, MidpointRounding.AwayFromZero).ToString("0", CultureInfo.InvariantCulture) + "%";

    /// <summary>
    /// Compact English summary of an account's remaining plan quota and estimated fresh context window tokens (#414).
    /// Returns "" when nothing is known. Contains no ';' or '"' (safe for Windows Terminal / bash arguments).
    /// </summary>
    public static string DescribeQuota(TabConfig tab, AccountLimits? limits, int? contextTokens, DateTimeOffset now, bool includeContext = true)
    {
        var parts = new List<string>();
        var current = limits?.AsOf(now);
        if (current is not null)
        {
            if (current.Session is { } s)
                parts.Add($"5 h {FormatPct(LimitPercent.Remaining(s.UsedPercent))} left ({FormatPct(s.UsedPercent)} used)");
            if (tab.Llm == "claude" && ClaudeFableUsage.IsFableModel(tab.Model) && current.Fable is { } f)
                parts.Add($"Fable week {FormatPct(LimitPercent.Remaining(f.UsedPercent))} left ({FormatPct(f.UsedPercent)} used)");
            if (current.Week is { } w)
                parts.Add($"week {FormatPct(LimitPercent.Remaining(w.UsedPercent))} left ({FormatPct(w.UsedPercent)} used)");
            if (current.Credits is { Available: true } c)
                parts.Add(c.Unlimited ? "unlimited credits" : !string.IsNullOrWhiteSpace(c.Balance) ? $"{Sanitize(c.Balance)} credits left" : "credits available");
            if (current.Spend is { } sp)
            {
                if (sp.UsedUsd is { } used && sp.LimitUsd is { } cap && cap > 0)
                    parts.Add($"spend ${Math.Max(0, cap - used).ToString("0.00", CultureInfo.InvariantCulture)} of ${cap.ToString("0.00", CultureInfo.InvariantCulture)} left");
                else
                    parts.Add($"spend limit {FormatPct(LimitPercent.Remaining(sp.UsedPercent))} left ({FormatPct(sp.UsedPercent)} used)");
            }
        }
        if (includeContext)
        {
            var capacity = contextTokens ?? (tab.Llm == "claude" ? AutoCompactModels.ClaudeContext(tab.Model) : null);
            if (capacity is > 0)
            {
                var tokenText = $"estimated fresh context ~{capacity.Value.ToString("N0", CultureInfo.InvariantCulture)} tokens";
                if (tab.CompactTokens is { } budget && budget > 0 && budget < capacity.Value)
                    tokenText += $" (auto-compact at {budget.ToString("N0", CultureInfo.InvariantCulture)})";
                parts.Add(tokenText);
            }
            else if (tab.CompactTokens is { } budget && budget > 0)
            {
                parts.Add($"auto-compact budget {budget.ToString("N0", CultureInfo.InvariantCulture)} tokens");
            }
        }
        return Sanitize(string.Join(", ", parts));
    }

    /// <summary>The new agent's first prompt with a handover, in English like the other prompts. No ';' or '"' (see Launcher.TabScript).</summary>
    public static string Prompt(string from, string to, string file, string? toQuota = null, string? fromQuota = null)
    {
        var sb = new System.Text.StringBuilder();
        sb.Append($"BoosterAI switched the agent of this tab from {Sanitize(from)} to {Sanitize(to)}. Read {file} for what the previous agent was doing (its recent prompts and replies, its last status, the switch details and the repository state), check the repository state and continue where it left off.");
        if (!string.IsNullOrWhiteSpace(fromQuota)) sb.Append($" Previous quota: {Sanitize(fromQuota)}.");
        if (!string.IsNullOrWhiteSpace(toQuota)) sb.Append($" New agent capacity: {Sanitize(toQuota)}.");
        sb.Append($" If the previous agent paused because its quota or token budget ran out, you are now running on {Sanitize(to)} in a fresh session and may resume.");
        return sb.ToString();
    }

    /// <summary>
    /// The restart's handover: the shell step that writes <see cref="File"/>, and the prompt the new CLI gets when the file came.
    /// </summary>
    public sealed record Plan(string Step, string File, string Prompt);

    /// <summary>
    /// The plan for a tab whose CLI ran as <paramref name="from"/> (cli-start at <paramref name="sinceMs"/>, epoch-ms) and restarts as
    /// <paramref name="to"/>. Paths are as the tab's shell sees them.
    /// </summary>
    public static Plan For(TabTrack track, TabConfig from, TabConfig to, long? sinceMs, SwitchContext? context = null)
    {
        var file = $"{track.Dir}/{FileName(track.Id)}";
        var now = context?.Now ?? DateTimeOffset.UtcNow;
        var fromLabel = Label(from, context?.FromAccount);
        var toLabel = Label(to, context?.ToAccount);
        var fromQuota = DescribeQuota(from, context?.FromLimits, contextTokens: null, now, includeContext: false);
        var toQuota = DescribeQuota(to, context?.ToLimits, context?.ToContextTokens, now, includeContext: true);
        var infoParts = new List<string>();
        if (fromQuota.Length > 0) infoParts.Add($"previous quota: {fromQuota}");
        if (toQuota.Length > 0) infoParts.Add($"new capacity: {toQuota}");
        var switchInfo = string.Join(" | ", infoParts);
        return new Plan(Step(track, from, file, sinceMs, toLabel, fromLabel, switchInfo), file, Prompt(fromLabel, toLabel, file, toQuota, fromQuota));
    }

    /// <summary>
    /// The shell step that writes the digest of <paramref name="from"/>'s session to <paramref name="file"/> (a path as the tab's shell
    /// sees it). <paramref name="to"/> is the new agent's label, or null for the digest Close all saves for the next start (#378).
    /// </summary>
    internal static string Step(TabTrack track, TabConfig from, string file, long? sinceMs, string? to, string? fromLabel = null, string? switchInfo = null, bool maintenance = false)
    {
        var account = from.AccountDirectory is { } dir ? Accounts.ShellPath(dir) : "''";
        List<string> args =
        [
            Launcher.Quote(file), Launcher.Quote(from.Llm), account, Launcher.Quote(PathMapping.ToWslPath(from.Directory).Trim() is { Length: > 0 } d ? d : "~"),
            (sinceMs ?? 0).ToString(CultureInfo.InvariantCulture), Launcher.Quote($"{track.Dir}/{TabChannel.EventsFile(track.Id)}"),
            Launcher.Quote($"{track.Dir}/{TranscriptHintFile(track.Id)}"), Launcher.Quote(fromLabel ?? Label(from)), Launcher.Quote(to ?? ""),
        ];
        if (to is null) args.Add(maintenance ? "maintenance" : "close");
        else if (!string.IsNullOrWhiteSpace(switchInfo)) args.Add(Launcher.Quote(Sanitize(switchInfo)));
        // A subshell that always succeeds, so it fits the && chain; timeout bounds a slow disk or git on /mnt/c.
        return $"(timeout -k 2 60 python3 {Launcher.Quote($"{track.Dir}/{ScriptFile}")} {string.Join(' ', args)} >/dev/null 2>&1 || true)";
    }

    /// <summary>
    /// Before a restart with a handover is queued: the current script goes to the session directory (also for a session of an older
    /// BoosterAI) and an earlier digest of the tab is removed, so a file after the restart is this one. Returns the local path the
    /// digest will have.
    /// </summary>
    public static string Prepare(TabSession session, string id)
    {
        WriteScript(session);
        var local = Path.Combine(session.Directory, FileName(id));
        File.Delete(local);
        return local;
    }

    /// <summary>Writes the digest script to the session directory (also for a session of an older BoosterAI).</summary>
    internal static void WriteScript(TabSession session) =>
        File.WriteAllText(Path.Combine(session.Directory, ScriptFile), Script.Replace("\r\n", "\n"));

    /// <summary>
    /// The digest (python3). Arguments: out file, previous agent, its account directory ("" = the agent's variable or usual
    /// directory), the tab's directory, the previous CLI's cli-start (epoch-ms, 0 unknown), the tab's events file, the claude
    /// transcript hint file, and the labels of the previous and new agent. Exit 0 with the file written; anything else writes nothing.
    /// claude and codex need a transcript; other agents get the status channel and git state alone.
    /// </summary>
    internal const string Script = """
import datetime, json, os, re, subprocess, sys, time

MAX = 24000
SLACK = 60000  # ms: the wall clock of WSL steps by seconds (#278); a file a minute older than cli-start still counts
SECRET_NAME = re.compile(r'KEY|TOKEN|SECRET|PASSWORD|PASSWD|CREDENTIAL', re.I)
PATTERNS = [re.compile(p) for p in (
    r'sk-[A-Za-z0-9_\-]{16,}', r'gh[pousr]_[A-Za-z0-9]{20,}', r'github_pat_[A-Za-z0-9_]{20,}', r'glpat-[A-Za-z0-9_\-]{16,}',
    r'xox[abposr]-[A-Za-z0-9\-]{10,}', r'AKIA[0-9A-Z]{16}', r'AIza[0-9A-Za-z_\-]{30,}',
    r'-----BEGIN [A-Z ]*PRIVATE KEY-----[\s\S]*?(?:-----END [A-Z ]*PRIVATE KEY-----|$)')]

def secrets():
    found = {v for k, v in os.environ.items() if SECRET_NAME.search(k) and len(v) >= 8}
    return sorted(found, key=len, reverse=True)

def redact(text, known):
    for s in known: text = text.replace(s, '[redacted]')
    for p in PATTERNS: text = p.sub('[redacted]', text)
    return text

def ms(stamp):
    if not isinstance(stamp, str): return None
    try: return int(datetime.datetime.fromisoformat(stamp.replace('Z', '+00:00')).timestamp() * 1000)
    except ValueError: return None

def lines(path, limit=6000000, need=None):
    with open(path, 'rb') as f:
        f.seek(0, 2)
        size = f.tell()
        start = max(0, size - limit)
        f.seek(start)
        data = f.read()
    rows = data.split(b'\n')
    if start > 0: rows = rows[1:]
    for row in rows:
        if not row.strip() or need is not None and not any(n in row for n in need): continue
        try: e = json.loads(row)
        except ValueError: continue
        if isinstance(e, dict): yield e

def first_ms(path):
    with open(path, 'rb') as f: head = f.read(4000000)
    for row in head.split(b'\n')[:200]:
        try: e = json.loads(row)
        except ValueError: continue
        if not isinstance(e, dict): continue
        p = e.get('payload') if isinstance(e.get('payload'), dict) else {}
        t = ms(p.get('timestamp')) or ms(e.get('timestamp'))
        if t: return t
    return None

def pick(cands, since):
    # cands: (mtime-ms, path). Changed after the CLI started; among them the session that began after it (a fresh start or a
    # /clear), the most recently written first; else (a continued conversation) the most recently written.
    after = [c for c in cands if c[0] >= since - SLACK]
    if not after: return None
    started = [c for c in after if (first_ms(c[1]) or 0) >= since - SLACK]
    return max(started or after)[1]

def mtime_ms(path):
    try: return int(os.stat(path).st_mtime * 1000)
    except OSError: return None

def claude_find(home, cwd, since, hint):
    try:
        with open(hint, encoding='utf-8') as f: hinted = f.read().strip()
    except OSError: hinted = ''
    if hinted.endswith('.jsonl') and (mtime_ms(hinted) or 0) >= since - SLACK: return hinted
    folder = os.path.join(home, 'projects', re.sub(r'[^A-Za-z0-9]', '-', cwd))
    cands = []
    try:
        for e in os.scandir(folder):
            if e.name.endswith('.jsonl') and e.is_file(): cands.append((int(e.stat().st_mtime * 1000), e.path))
    except OSError: return None
    return pick(cands, since)

def same_dir(a, b):
    try: return os.path.realpath(a) == os.path.realpath(b)
    except (OSError, ValueError): return False

def codex_find(home, cwd, since):
    cands, stack, seen = [], [os.path.join(home, 'sessions')], 0
    while stack and seen < 20000:
        try: entries = list(os.scandir(stack.pop()))
        except OSError: continue
        for e in entries:
            seen += 1
            try:
                if e.is_dir(follow_symlinks=False): stack.append(e.path)
                elif e.name.startswith('rollout-') and e.name.endswith('.jsonl'):
                    m = int(e.stat().st_mtime * 1000)
                    if m >= since - SLACK: cands.append((m, e.path))
            except OSError: pass
    mine = []
    for m, path in cands:
        try:
            with open(path, 'rb') as f: meta = json.loads(f.readline(8000000))
        except (OSError, ValueError): continue
        p = meta.get('payload') if isinstance(meta, dict) else None
        if isinstance(p, dict) and isinstance(p.get('cwd'), str) and same_dir(p['cwd'], cwd): mine.append((m, path))
    return pick(mine, since)

def claude_prompt(c):
    if isinstance(c, list):
        if any(isinstance(b, dict) and b.get('type') == 'tool_result' for b in c): return ''
        c = '\n'.join(b['text'] for b in c if isinstance(b, dict) and b.get('type') == 'text' and isinstance(b.get('text'), str))
    if not isinstance(c, str): return ''
    s = c.strip()
    name = re.search(r'<command-name>(.*?)</command-name>', s, re.S)
    if name:
        args = re.search(r'<command-args>(.*?)</command-args>', s, re.S)
        return (name.group(1).strip() + ' ' + (args.group(1).strip() if args else '')).strip()
    # Text the CLI adds itself (task notifications, command output, reminders) starts with a tag.
    return '' if s.startswith('<') else s

def claude_turns(path):
    turns = []
    for e in lines(path, need=(b'"user"', b'"assistant"')):
        kind = e.get('type')
        if kind not in ('user', 'assistant') or e.get('isSidechain') or e.get('isMeta'): continue
        m = e.get('message')
        if not isinstance(m, dict): continue
        c = m.get('content')
        if kind == 'user':
            text = claude_prompt(c)
            if text: turns.append([text, []])
            continue
        blocks = c if isinstance(c, list) else [{'type': 'text', 'text': c}]
        for b in blocks:
            if isinstance(b, dict) and b.get('type') == 'text' and isinstance(b.get('text'), str) and b['text'].strip():
                if not turns: turns.append(['', []])
                turns[-1][1].append(b['text'].strip())
    return turns

def codex_turns(path):
    turns = []
    for e in lines(path, need=(b'"message"',)):
        p = e.get('payload')
        if e.get('type') != 'response_item' or not isinstance(p, dict) or p.get('type') != 'message': continue
        texts = [b['text'].strip() for b in p.get('content') or []
                 if isinstance(b, dict) and b.get('type') in ('input_text', 'output_text') and isinstance(b.get('text'), str)]
        if p.get('role') == 'user':
            # Context the CLI adds itself (environment, AGENTS.md) is not a prompt.
            text = '\n'.join(t for t in texts if t and not t.startswith('<') and not t.startswith('# AGENTS.md'))
            if text: turns.append([text, []])
        elif p.get('role') == 'assistant':
            text = '\n'.join(t for t in texts if t)
            if text:
                if not turns: turns.append(['', []])
                turns[-1][1].append(text)
    return turns

def channel(events, since):
    status, questions = None, {}
    try: rows = list(lines(events, limit=1 << 20))
    except OSError: return None, []
    for e in rows:
        v, at = e.get('v'), e.get('at')
        if not isinstance(v, int) or v < 1 or not isinstance(at, (int, float)) or at < since: continue
        if e.get('kind') == 'status' and isinstance(e.get('state'), str):
            status = (e['state'], str(e.get('text') or '')[:2000])
        elif e.get('kind') == 'question' and isinstance(e.get('id'), str) and isinstance(e.get('text'), str):
            exp = e.get('expires_at')
            exp = exp if isinstance(exp, (int, float)) and not isinstance(exp, bool) and exp > at else None
            questions.pop(e['id'], None)
            questions[e['id']] = (e['text'][:2000], at, exp)
        elif e.get('kind') == 'question-cancelled' and isinstance(e.get('id'), str):
            pending = questions.get(e['id'])
            if pending and e.get('question_at') == pending[1]: del questions[e['id']]
    answers = events[:-len('.events')] + '.answers' if events.endswith('.events') else events + '.answers'
    now = time.time() * 1000
    open_q = [t for i, (t, _, exp) in questions.items()
              if '/' not in i and not os.path.exists(os.path.join(answers, i)) and (exp is None or now < exp)]
    return status, open_q[-3:]

def git(cwd, *args):
    try:
        r = subprocess.run(['git', '-C', cwd, *args], capture_output=True, text=True, errors='replace', timeout=20)
    except (OSError, subprocess.SubprocessError): return None
    return r.stdout.rstrip() if r.returncode == 0 else None

def head(text, n):
    return text if len(text) <= n else text[:n].rstrip() + ' […]'

def tail(text, n):
    return text if len(text) <= n else '[…] ' + text[-n:].lstrip()

def fence(text):
    return '```text\n' + text.replace('```', "'''") + '\n```'

def main():
    out, agent, account, cwd, since, events, hint, old, new = sys.argv[1:10]
    maintenance = sys.argv[10:11] == ['maintenance']
    closing = maintenance or sys.argv[10:11] == ['close']
    switch_info = '' if closing else (sys.argv[10] if len(sys.argv) > 10 else '')
    since = int(since or 0)
    cwd = os.path.expanduser(cwd)
    try: os.remove(out)
    except OSError: pass
    path, turns = None, []
    if agent == 'claude':
        path = claude_find(account or os.environ.get('CLAUDE_CONFIG_DIR') or os.path.expanduser('~/.claude'), cwd, since, hint)
        turns = claude_turns(path) if path else []
    elif agent == 'codex':
        path = codex_find(account or os.environ.get('CODEX_HOME') or os.path.expanduser('~/.codex'), cwd, since)
        turns = codex_turns(path) if path else []
    if agent in ('claude', 'codex') and not turns: return 3
    status, questions = channel(events, since)
    status_text = git(cwd, 'status', '--short', '--branch')
    log = git(cwd, 'log', '--oneline', '--decorate', '-n', '10')
    if not turns and status is None and not questions and status_text is None: return 3

    now = datetime.datetime.now().strftime('%Y-%m-%d %H:%M')
    what = (f'BoosterAI closed this tab with Close all ({now}) after its agent ({old}) saved its work, and saved this digest '
            'for the next start' if closing else f'BoosterAI switched the agent of this tab from {old} to {new} ({now})')
    if maintenance:
        what = f'Before restarting WSL, BoosterAI captured the available state of this tab ({old}, {now}). No agent save turn was run and unsaved process state is not preserved'
    top = ['# BoosterAI handover', '',
           f'{what}. This digest was built from the previous session without any model call; replies are shortened and it may be incomplete.', '',
           f'- Directory: {cwd}',
           f'- Previous session: {os.path.basename(path)} ({agent})' if path else f'- Previous session: {agent}, no transcript read (status channel and git only)']
    if not closing:
        top.append(f'- Previous agent and model: {old}')
        top.append(f'- New agent and model: {new}')
        if switch_info:
            top.append(f'- Quota and context estimate: {switch_info}')
        top.append(f'- Switch note: This is a fresh session on {new}. If the previous agent paused because its quota or token budget ran out, check the new capacity above and continue the task.')
    end = []
    if status or questions:
        end += ['', '## Latest status (tab status channel)']
        if status: end.append(f'- {status[0]}: {status[1]}')
        end += [f'- Open question: {q}' for q in questions]
    if status_text is not None or log is not None:
        end += ['', '## Repository state']
        if status_text is not None: end += ['', 'git status --short --branch:', fence(head('\n'.join(status_text.split('\n')[:60]), 4000))]
        if log: end += ['', 'Recent commits:', fence(head(log, 2000))]
    known = secrets()
    fixed = redact('\n'.join(top + end), known)
    budget = MAX - len(fixed.encode('utf-8')) - 200
    body = []
    for prompt, replies in reversed(turns[-10:]):
        part = []
        if prompt: part += ['', '### User', '', head(prompt, 2000)]
        if replies: part += ['', f'### Agent ({agent})', '', tail('\n\n'.join(replies), 1500)]
        text = redact('\n'.join(part), known)
        if len(text.encode('utf-8')) > budget: break
        budget -= len(text.encode('utf-8'))
        body.insert(0, text)
    conv = ['', '## Recent conversation (oldest first)'] + body if body else []
    doc = redact('\n'.join(top + conv + end), known) + '\n'
    data = doc.encode('utf-8')[:MAX].decode('utf-8', 'ignore').encode('utf-8')
    tmp = out + '.tmp'
    fd = os.open(tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC, 0o600)
    with os.fdopen(fd, 'wb') as f: f.write(data)
    os.replace(tmp, out)
    return 0

try: sys.exit(main())
except Exception: sys.exit(4)
""";
}

public sealed partial class TabViewModel
{
    /// <summary>
    /// The answer for the next in-place restart (#375): true to hand over, false to start without, null for the setting
    /// (<see cref="Handoff.Default"/>). Set by the ↻ question or the switch question's checkbox; the restart takes it.
    /// </summary>
    internal bool? SendContext { get; set; }

    /// <summary>The local path of the digest a queued restart writes (#375), until its new CLI starts; null for none.</summary>
    internal string? HandoffFile { get; set; }
}

public sealed partial class MainViewModel
{
    /// <summary>
    /// Whether ↻ on a changed running tab asks first (#375): the setting is Ask, the change starts the agent fresh (another agent,
    /// account or a model change that cannot keep the conversation) and a handover applies. A waiting switch has its own answer.
    /// </summary>
    internal bool AsksHandoff(TabViewModel tab) =>
        Handoff.Normalize(_cfg.ContextHandoff) == Handoff.Ask && tab is { IsAlive: true, IsChanged: true, PendingSwitch: null }
        && !tab.RestartResumes && Handoff.Applies(tab.LaunchedAs, tab.ToConfig(forLaunch: true));

    /// <summary>Whether the switch question shows the "Send along the context" checkbox (#375): only with the setting on Ask.</summary>
    internal bool AsksSwitchHandoff => Handoff.Normalize(_cfg.ContextHandoff) == Handoff.Ask;
}

public sealed partial class MainViewModel
{
    /// <summary>
    /// Screenshots (--window resume, #378): the Start all question as if Close all had saved the context of the first AI tabs
    /// (two hours ago, with their own agent); nothing is read or written.
    /// </summary>
    internal ChoiceQuestion SampleResumeQuestion()
    {
        var ai = Tabs.Where(t => t.IsAi).ToList();
        var saved = ai.Take(Math.Max(1, ai.Count - 1)).Take(3)
            .Select(t => new ResumeCandidate(t.Id, t.Name, Handoff.Label(t.ToConfig(forLaunch: true)), DateTime.UtcNow.AddHours(-2), "")).ToList();
        var ids = saved.Select(c => c.TabId).ToHashSet();
        return ChoiceQuestion.Resume(saved, Tabs.Where(t => t.Enabled && !ids.Contains(t.Id)).Select(t => t.Name));
    }

    /// <summary>Screenshots (--window handoff): the first AI tab ran claude and is now set to codex, so ↻ asks about the context.</summary>
    internal TabViewModel SampleHandoffTab()
    {
        var tab = Tabs.First(t => t.IsAi);
        tab.LaunchedAs = tab.ToConfig(forLaunch: true);
        tab.SetState(TabState.Running, null, activity: Activity.Idle);
        tab.Llm = tab.Llm == "codex" ? "claude" : "codex";
        tab.Model = Catalog.ModelsFor(tab.Llm).FirstOrDefault(m => m != Catalog.StandardModel) ?? Catalog.StandardModel;
        return tab;
    }
}
