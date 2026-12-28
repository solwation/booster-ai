using System.Diagnostics;
using System.Text.Json;

namespace BoosterAI;

/// <summary>
/// What Codex's app-server says about an account's earned rate-limit resets (#274): how many are available and whether the
/// account's ordinary usage is used up right now (<see cref="Exhausted"/>: a window at 100 %, a reached limit, or usage not allowed).
/// </summary>
public sealed record ResetCredits(int Available, bool Exhausted);

/// <summary>
/// A workspace's monthly credit limit for the account (#297): Codex's app-server returns it as <c>rateLimits.individualLimit</c>
/// (<c>limit</c> and <c>used</c> as strings of Codex credits, <c>remainingPercent</c>, <c>resetsAt</c> in Unix seconds) when the
/// workspace has spend control. In Codex credits, never money. <see cref="UsedPercent"/> is 100 minus the server's remaining share
/// when it gave one, else <see cref="Used"/> of <see cref="Limit"/>.
/// </summary>
public sealed record MonthlyCredits(decimal Limit, decimal Used, double UsedPercent, DateTimeOffset? ResetsAt);

/// <summary>One <c>account/rateLimits/read</c> of a Codex account: its resets (#274) and its monthly credit limit (#297), each null while unknown.</summary>
public sealed record CodexAppRead(ResetCredits? Resets, MonthlyCredits? Monthly = null)
{
    public static readonly CodexAppRead None = new(null, null);
    internal AccountLimits? QuotaLimits { get; init; }
    internal bool? UsageBlocked { get; init; }
    internal QuotaReadStatus Status { get; init; } = QuotaReadStatus.Failed;
}

/// <summary>The answer to one redemption (#274); <see cref="Failed"/> covers no answer, an error and an unknown outcome.</summary>
public enum ResetOutcome { Reset, AlreadyRedeemed, NothingToReset, NoCredit, Failed }

/// <summary>
/// Reads and redeems Codex's earned rate-limit resets (#274) through <c>codex app-server</c>, the documented JSON-RPC interface:
/// <c>account/rateLimits/read</c> gives <c>rateLimitResetCredits.availableCount</c>, and <c>account/rateLimitResetCredit/consume</c>
/// with an idempotency key uses exactly one. Runs like <see cref="AccountLimitsProbe"/> (<c>bash -lic</c>, through <c>wsl.exe</c> on
/// Windows) with the account's <c>CODEX_HOME</c>. A small Python driver starts the server in its own process group, sends the two
/// requests, prints one marker line with the answer and always kills the group; an outer timeout bounds it, and
/// <see cref="Prerequisites.Run"/> kills the shell's tree if even that hangs. Claude and agy expose no such interface (see the issue).
/// </summary>
public static class CodexResets
{
    internal const string Marker = "BOOSTER_RESETS=";
    internal static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <summary>How often an account's count is read again on its own; a redemption reads it again at once.</summary>
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);

    /// <summary>
    /// The driver: argv[1] "read" or "consume", argv[2] the account's directory ("" for the default), argv[3] the idempotency key.
    /// Prints the marker with {"result": ...} or {"error": "..."}; never the server's other output.
    /// </summary>
    internal const string Driver = """
import calendar, json, os, re, select, signal, subprocess, sys, time
mode, home = sys.argv[1], sys.argv[2]
key = sys.argv[3] if len(sys.argv) > 3 else ''
env = dict(os.environ)
if home: env['CODEX_HOME'] = os.path.expanduser(home)
else: env.pop('CODEX_HOME', None)
# Explicit account selection must not inherit another account's API authentication.
for name in ('OPENAI_API_KEY', 'CODEX_API_KEY', 'CODEX_AUTH_TOKEN', 'CODEX_ACCESS_TOKEN'): env.pop(name, None)
deadline = time.monotonic() + 20
out = {'error': 'no answer'}
proc = None
def interrupted(signum, frame):
    raise TimeoutError()
signal.signal(signal.SIGTERM, interrupted)
def send(msg):
    proc.stdin.write((json.dumps(msg) + '\n').encode())
    proc.stdin.flush()
def stale_login():
    # Codex renews a login on its own after 8 days, in the background. This server is stopped as soon as it has answered, which
    # could lose the renewed login: the old refresh token works only once (#782). So renew it before that, and wait for the answer.
    try:
        with open(os.path.join(env.get('CODEX_HOME') or os.path.expanduser('~/.codex'), 'auth.json')) as f: at = json.load(f).get('last_refresh')
        return time.time() - calendar.timegm(time.strptime(at[:19], '%Y-%m-%dT%H:%M:%S')) > 7 * 86400
    except Exception: return False
def renew():
    send({'id': 3, 'method': 'account/read', 'params': {'refreshToken': True}})
    return answer(3) is not None
def limits(id):
    send({'id': id, 'method': 'account/rateLimits/read', 'params': {'excludeResetCreditDetails': True}})
    return answer(id)
def answer(want):
    buf = b''
    while time.monotonic() < deadline:
        ready, _, _ = select.select([proc.stdout], [], [], max(0.05, deadline - time.monotonic()))
        if not ready: continue
        chunk = os.read(proc.stdout.fileno(), 65536)
        if not chunk: return None
        buf += chunk
        if len(buf) > 262144: return None
        while b'\n' in buf:
            line, buf = buf.split(b'\n', 1)
            try: msg = json.loads(line)
            except Exception: continue
            if isinstance(msg, dict) and msg.get('id') == want and ('result' in msg or 'error' in msg): return msg
    return None
try:
    # Unknown positional arguments can be prompts in older CLIs. Confirm the subcommand using help only.
    probe = None
    try:
        probe = subprocess.Popen(['codex', '--help'], stdin=subprocess.DEVNULL, stdout=subprocess.PIPE,
                                 stderr=subprocess.DEVNULL, env=env, cwd='/tmp', start_new_session=True)
        help_output, _ = probe.communicate(timeout=4)
        supported = probe.returncode == 0 and re.search(rb'^\s+app-server(?:\s|$)', help_output, re.MULTILINE)
    finally:
        if probe is not None:
            try: os.killpg(probe.pid, signal.SIGKILL)
            except ProcessLookupError: pass
            probe.wait(timeout=2)
    if not supported: raise NotImplementedError()
    proc = subprocess.Popen(['codex', 'app-server'], stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL,
                            env=env, cwd='/tmp', start_new_session=True)
    send({'id': 1, 'method': 'initialize', 'params': {'clientInfo': {'name': 'boosterai', 'version': '1'}}})
    initialized = answer(1)
    if initialized is not None and 'result' in initialized:
        send({'method': 'initialized'})
        if mode == 'consume':
            send({'id': 2, 'method': 'account/rateLimitResetCredit/consume', 'params': {'idempotencyKey': key}})
            msg = answer(2)
        else:
            renewed = stale_login()
            if renewed: renew()
            msg = limits(2)
            error = msg.get('error') if msg is not None else None
            # The limits read does not renew an expired login by itself: do it once, then read again.
            if not renewed and isinstance(error, dict) and re.search(r'\b401\b|unauthorized', str(error.get('message')), re.IGNORECASE) and renew():
                msg = limits(4) or msg
        if msg is None: out = {'error': 'no answer'}
        elif 'result' in msg: out = {'result': msg['result']}
        else:
            err = msg.get('error')
            text = err.get('message') if isinstance(err, dict) else None
            out = {'error': text[:300] if isinstance(text, str) else 'error', 'code': err.get('code') if isinstance(err, dict) else None}
    elif initialized is not None:
        out = {'error': 'initialize rejected', 'code': -32601}
except NotImplementedError:
    out = {'error': 'app-server unavailable', 'code': -32601}
except Exception as e:
    out = {'error': type(e).__name__}
finally:
    signal.signal(signal.SIGTERM, signal.SIG_IGN)
    if proc is not None:
        try: os.killpg(proc.pid, signal.SIGTERM)
        except Exception: pass
        try: proc.wait(timeout=2)
        except Exception:
            try: os.killpg(proc.pid, signal.SIGKILL)
            except Exception: pass
            try: proc.wait(timeout=2)
            except Exception: pass
        # The server may exit before a child that ignores SIGTERM. Always finish the group.
        try: os.killpg(proc.pid, signal.SIGKILL)
        except ProcessLookupError: pass
print('BOOSTER_RESETS=' + json.dumps(out))
""";

    /// <summary>The bash that runs <see cref="Driver"/>; <paramref name="key"/> must be a GUID for a redemption.</summary>
    internal static string Script(string mode, string? directory, string? key = null)
    {
        if (mode is not ("read" or "consume")) throw new ArgumentException("Unknown mode.", nameof(mode));
        if (directory is not null && !Accounts.IsValidDirectory(directory))
            throw new ArgumentException("Invalid Codex account directory.", nameof(directory));
        if (mode == "consume" && !Guid.TryParseExact(key, "D", out _)) throw new ArgumentException("The key must be a GUID.", nameof(key));
        var dir = directory is null ? "''" : Accounts.ShellPath(directory);
        return $"cd /tmp && timeout -k 2 25 python3 - {mode} {dir} {(mode == "consume" ? key : "''")} <<'PY'\n{Driver}\nPY";
    }

    internal static ProcessStartInfo Command(string distro, string script) =>
        OperatingSystem.IsWindows()
            ? Prerequisites.Hidden("wsl.exe", ["-d", distro, "--exec", "bash", "-lic", script])
            : Prerequisites.Hidden("bash", ["-lic", script]);

    /// <summary>
    /// Reads the account's resets and monthly credit limit (blocking, bounded by <see cref="Limit"/>); each null when unknown. Call it
    /// off the UI thread.
    /// </summary>
    public static CodexAppRead Read(string distro, string? directory)
    {
        var (started, code, output) = Prerequisites.Run(Command(distro, Script("read", directory)), Limit);
        return started && code == 0 ? ParseApp(output) : CodexAppRead.None;
    }

    /// <summary>Both parts of one read's output (#297): the resets and the monthly credit limit.</summary>
    public static CodexAppRead ParseApp(string? output)
    {
        var read = new CodexAppRead(ParseRead(output), ParseMonthly(output));
        using var doc = Document(output);
        if (Result(doc) is not { } result)
        {
            var status = QuotaReadStatus.Failed;
            if (doc?.RootElement is { ValueKind: JsonValueKind.Object } error)
            {
                if (error.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var n) && n == -32601) status = QuotaReadStatus.Unavailable;
                if (error.TryGetProperty("error", out var text) && text.ValueKind == JsonValueKind.String
                    && new[] { "unauthorized", "not logged in", "not authenticated", "sign in", "401", "403" }.Any(word => text.GetString()!.Contains(word, StringComparison.OrdinalIgnoreCase)))
                    status = QuotaReadStatus.Authentication;
            }
            return read with { Status = status };
        }
        read = read with { Status = QuotaReadStatus.Current };
        bool? blocked = result.TryGetProperty("ordinaryUsageAllowed", out var allowed) ? allowed.ValueKind switch
        {
            JsonValueKind.False => true,
            JsonValueKind.True => false,
            _ => null
        } : null;
        if (!result.TryGetProperty("rateLimits", out var limits) || limits.ValueKind != JsonValueKind.Object)
            return blocked is null ? read : read with { QuotaLimits = AccountLimits.Unknown, UsageBlocked = blocked };
        if (blocked is null && limits.TryGetProperty("rateLimitReachedType", out var reached) && reached.ValueKind == JsonValueKind.String)
            blocked = true;

        LimitWindow? session = null, week = null;
        var incomplete = false;
        foreach (var name in new[] { "primary", "secondary" })
        {
            if (!limits.TryGetProperty(name, out var item)) { incomplete = true; continue; }
            if (item.ValueKind == JsonValueKind.Null) continue;
            if (item.ValueKind != JsonValueKind.Object
                || !item.TryGetProperty("usedPercent", out var percent) || percent.ValueKind != JsonValueKind.Number
                || !percent.TryGetDouble(out var used) || !double.IsFinite(used) || used is < 0 or > 1000
                || !item.TryGetProperty("windowDurationMins", out var span) || span.ValueKind != JsonValueKind.Number
                || !span.TryGetInt32(out var minutes))
            {
                incomplete = true;
                continue;
            }
            DateTimeOffset? reset = item.TryGetProperty("resetsAt", out var resetValue) && resetValue.ValueKind == JsonValueKind.Number
                && resetValue.TryGetInt64(out var seconds) && seconds is > 0 and < 253402300800 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
            var window = new LimitWindow(used, reset, minutes);
            if (minutes is > 0 and <= 24 * 60) session ??= window;
            else if (minutes is >= 6 * 24 * 60 and <= 8 * 24 * 60) week ??= window;
            else incomplete = true;
        }
        LimitCredits? credits = limits.TryGetProperty("credits", out var c) && c.ValueKind == JsonValueKind.Object
            ? new LimitCredits(c.TryGetProperty("hasCredits", out var has) && has.ValueKind == JsonValueKind.True,
                c.TryGetProperty("unlimited", out var unlimited) && unlimited.ValueKind == JsonValueKind.True,
                c.TryGetProperty("balance", out var balance) && balance.ValueKind == JsonValueKind.String && balance.GetString() is { Length: <= 40 } b
                    && !b.Any(char.IsControl) ? b : null) : null;
        if (session is null && week is null && credits is null)
            return read with { Status = read.Monthly is not null ? QuotaReadStatus.Current : QuotaReadStatus.Unavailable, UsageBlocked = blocked };
        return read with
        {
            QuotaLimits = new AccountLimits(session, week, credits, null)
            {
                SessionAbsent = !incomplete && session is null && week is not null,
                WeekAbsent = !incomplete && week is null && session is not null,
            },
            UsageBlocked = blocked
        };
    }

    /// <summary>
    /// The monthly credit limit (#297) from <c>rateLimits.individualLimit</c>; null when the field is missing or null (most plans)
    /// or broken. <c>limit</c> must be a positive number of credits and <c>used</c> a non-negative one (strings, as the server sends
    /// them, or plain numbers); a broken <c>remainingPercent</c> falls back to used of limit, and a broken <c>resetsAt</c> to no reset time.
    /// </summary>
    public static MonthlyCredits? ParseMonthly(string? output)
    {
        using var doc = Document(output);
        if (Result(doc) is not { } result || !result.TryGetProperty("rateLimits", out var limits) || limits.ValueKind != JsonValueKind.Object
            || !limits.TryGetProperty("individualLimit", out var monthly) || monthly.ValueKind != JsonValueKind.Object) return null;
        if (Credits(monthly, "limit") is not { } cap || cap <= 0 || Credits(monthly, "used") is not { } used || used < 0) return null;
        double percent;
        if (monthly.TryGetProperty("remainingPercent", out var left) && left.ValueKind == JsonValueKind.Number
            && left.TryGetDouble(out var remaining) && remaining is >= 0 and <= 100)
            percent = 100 - remaining;
        else percent = (double)(used / cap * 100);
        DateTimeOffset? resets = monthly.TryGetProperty("resetsAt", out var at) && at.ValueKind == JsonValueKind.Number
            && at.TryGetInt64(out var seconds) && seconds is > 0 and < 253402300800 ? DateTimeOffset.FromUnixTimeSeconds(seconds) : null;
        return new MonthlyCredits(cap, used, percent, resets);
    }

    /// <summary>A number of credits given as a string ("5000", "1200.5") or a number; null for anything else or an absurd size.</summary>
    private static decimal? Credits(JsonElement parent, string name)
    {
        if (!parent.TryGetProperty(name, out var e)) return null;
        decimal value;
        if (e.ValueKind == JsonValueKind.String)
        {
            if (!decimal.TryParse(e.GetString()?.Trim(), System.Globalization.NumberStyles.AllowDecimalPoint | System.Globalization.NumberStyles.AllowLeadingSign,
                System.Globalization.CultureInfo.InvariantCulture, out value)) return null;
        }
        else if (e.ValueKind != JsonValueKind.Number || !e.TryGetDecimal(out value)) return null;
        return value is >= -1e12m and <= 1e12m ? value : null;
    }

    /// <summary>Redeems one reset with <paramref name="key"/> (blocking); retrying with the same key never uses a second one.</summary>
    public static ResetOutcome Consume(string distro, string? directory, Guid key)
    {
        var (started, code, output) = Prerequisites.Run(Command(distro, Script("consume", directory, key.ToString("D"))), Limit);
        return started && code == 0 ? ParseConsume(output) : ResetOutcome.Failed;
    }

    private static JsonElement? Result(JsonDocument? doc)
    {
        if (doc is null) return null;
        var root = doc.RootElement;
        return root.ValueKind == JsonValueKind.Object && root.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.Object ? r : null;
    }

    private static JsonDocument? Document(string? output)
    {
        var line = (output ?? "").Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith(Marker, StringComparison.Ordinal));
        if (line is null || line.Length > 64 * 1024) return null;
        try { return JsonDocument.Parse(line[Marker.Length..]); }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// The count and whether usage is used up, from <c>account/rateLimits/read</c>'s result. Null when the server gave no count
    /// (<c>rateLimitResetCredits</c> null: the service does not say) or the answer is broken; never a guessed zero.
    /// </summary>
    public static ResetCredits? ParseRead(string? output)
    {
        using var doc = Document(output);
        if (Result(doc) is not { } result) return null;
        if (!result.TryGetProperty("rateLimitResetCredits", out var credits) || credits.ValueKind != JsonValueKind.Object
            || !credits.TryGetProperty("availableCount", out var count) || count.ValueKind != JsonValueKind.Number
            || !count.TryGetInt64(out var available) || available is < 0 or > 1000) return null;
        var exhausted = result.TryGetProperty("ordinaryUsageAllowed", out var allowed) && allowed.ValueKind == JsonValueKind.False;
        if (result.TryGetProperty("rateLimits", out var limits) && limits.ValueKind == JsonValueKind.Object)
        {
            exhausted |= limits.TryGetProperty("rateLimitReachedType", out var reached) && reached.ValueKind == JsonValueKind.String;
            foreach (var name in new[] { "primary", "secondary" })
                exhausted |= limits.TryGetProperty(name, out var w) && w.ValueKind == JsonValueKind.Object
                    && w.TryGetProperty("usedPercent", out var used) && used.ValueKind == JsonValueKind.Number
                    && used.TryGetDouble(out var percent) && percent >= 100;
        }
        return new ResetCredits((int)available, exhausted);
    }

    /// <summary>The outcome of <c>account/rateLimitResetCredit/consume</c>; anything else, an error or no answer is <see cref="ResetOutcome.Failed"/>.</summary>
    public static ResetOutcome ParseConsume(string? output)
    {
        using var doc = Document(output);
        if (Result(doc) is not { } result || !result.TryGetProperty("outcome", out var outcome) || outcome.ValueKind != JsonValueKind.String)
            return ResetOutcome.Failed;
        return outcome.GetString() switch
        {
            "reset" => ResetOutcome.Reset,
            "alreadyRedeemed" => ResetOutcome.AlreadyRedeemed,
            "nothingToReset" => ResetOutcome.NothingToReset,
            "noCredit" => ResetOutcome.NoCredit,
            _ => ResetOutcome.Failed,
        };
    }

    /// <summary>Whether the redemption used a reset (now or with the same key before): only then is the count read again as success.</summary>
    public static bool Succeeded(ResetOutcome outcome) => outcome is ResetOutcome.Reset or ResetOutcome.AlreadyRedeemed;
}
