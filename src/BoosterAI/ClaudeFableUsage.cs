using System.Diagnostics;
using System.Text.Json;

namespace BoosterAI;

/// <summary>
/// What one structured /usage read reports beyond the status line: the Fable window and the account's usage credits (#428,
/// <c>rate_limits.extra_usage</c>), which the status line input does not carry.
/// </summary>
internal sealed record ClaudeUsageReport(LimitWindow? Fable, LimitCredits? Credits)
{
    public LimitWindow? Session { get; init; }
    public LimitWindow? Week { get; init; }

    /// <summary>When BoosterAI started the read (#430), so an old value can say how old it is.</summary>
    public DateTimeOffset? At { get; init; }
}

/// <summary>
/// Reads the Fable window and the usage credits (#428) from Claude Code's structured /usage output, at most once per account every
/// five minutes. /usage runs no model turn, so the read costs no quota.
/// </summary>
internal sealed class ClaudeFableUsage(Func<string, string?, ClaudeUsageReport?> read)
{
    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(25);
    private sealed class Entry
    {
        internal DateTimeOffset At;
        internal Task<ClaudeUsageReport?> Read = Task.FromResult<ClaudeUsageReport?>(null);
        internal ClaudeUsageReport? Previous;
        internal int Failures;
        internal QuotaReadStatus Status;
    }
    private readonly Dictionary<(string Distro, string? Directory), Entry> _cache = [];
    private readonly object _lock = new();

    internal ClaudeFableUsage() : this((distro, directory) => DefaultRead(distro, directory)) { }

    /// <summary>The real /usage process; tests replace it so no run reaches the developer's Claude account.</summary>
    internal static Func<string, string?, ClaudeUsageReport?> DefaultRead { get; set; } = Read;

    /// <summary>A reader that only knows the Fable window (tests).</summary>
    internal ClaudeFableUsage(Func<string, string?, LimitWindow?> read) : this((d, k) => new ClaudeUsageReport(read(d, k), null)) { }

    internal async Task<LimitWindow?> ReadAsync(string distro, string? directory, DateTimeOffset now) =>
        (await ReadReportAsync(distro, directory, now))?.Fable;

    internal Task<ClaudeUsageReport?> ReadReportAsync(string distro, string? directory, DateTimeOffset now)
    {
        lock (_lock)
        {
            var key = (distro, directory);
            if (!_cache.TryGetValue(key, out var cached)) _cache[key] = cached = new Entry();
            var previousLimits = cached.Previous is { } p ? new AccountLimits(p.Session, p.Week, p.Credits, p.At) { Fable = p.Fable } : AccountLimits.Unknown;
            if (!cached.Read.IsCompleted || cached.At != default && now - cached.At < QuotaRefresh.RetryInterval(cached.Failures)
                && !QuotaRefresh.CrossedReset(previousLimits, cached.At, now)) return cached.Read;
            cached.At = now;
            cached.Read = Task.Run(() =>
            {
                ClaudeUsageReport? report;
                var failure = QuotaReadStatus.Failed;
                try { report = read(distro, directory); }
                catch (QuotaReadException e) { report = null; failure = e.Status; }
                catch (Exception e) when (e is not OutOfMemoryException) { report = null; }
                lock (_lock)
                {
                    if (report is not null)
                    {
                        cached.Previous = report with { At = now };
                        cached.Failures = 0;
                        cached.Status = QuotaReadStatus.Current;
                    }
                    else
                    {
                        cached.Failures = QuotaRefresh.CountFailure(cached.Failures, failure);
                        cached.Status = failure;
                    }
                    return cached.Previous;
                }
            });
            return cached.Read;
        }
    }

    /// <summary>The next read starts at once: the account has just logged in (#782). The last known values stay.</summary>
    internal void Expire(string distro, string? directory)
    {
        lock (_lock) if (_cache.TryGetValue((distro, directory), out var cached)) (cached.At, cached.Failures) = (default, 0);
    }

    internal QuotaReadStatus Status(string distro, string? directory)
    {
        lock (_lock) return _cache.GetValueOrDefault((distro, directory))?.Status ?? QuotaReadStatus.Unchecked;
    }

    internal LimitWindow? LastRead(string distro, string? directory) => LastReport(distro, directory)?.Fable;

    internal ClaudeUsageReport? LastReport(string distro, string? directory)
    {
        lock (_lock) return _cache.GetValueOrDefault((distro, directory))?.Previous;
    }

    internal static string Script(string? directory)
    {
        if (directory is not null && !Accounts.IsValidDirectory(directory))
            throw new ArgumentException("Invalid Claude account directory.", nameof(directory));

        var home = directory is null ? "unset CLAUDE_CONFIG_DIR\n" : $"export CLAUDE_CONFIG_DIR={Accounts.ShellPath(directory)}\ntest -d \"$CLAUDE_CONFIG_DIR\" || exit 1\n";
        // /usage is a local command only in sufficiently recent Claude Code releases. An older print CLI could send it as a
        // model prompt. Never try it there; --max-turns 0 does NOT prevent a first model request.
        return "cd /tmp || exit 1\n" + home + """
for name in ${!ANTHROPIC_@} ${!CLAUDE_@}; do [[ "$name" == CLAUDE_CONFIG_DIR ]] || unset "$name"; done
unset CLAUDECODE
""" + "\n" + """
version=$(timeout -k 1 4 claude --version 2>/dev/null)
if [[ "$version" =~ ^2\.([0-9]+)\.([0-9]+)([[:space:]]|$) ]] && (( 10#${BASH_REMATCH[1]} > 1 || (10#${BASH_REMATCH[1]} == 1 && 10#${BASH_REMATCH[2]} >= 346) )); then
    exec timeout -k 2 12 claude --safe-mode --no-session-persistence --tools '' -p --output-format stream-json --verbose /usage
fi
printf '%s\n' BOOSTER_USAGE_UNAVAILABLE
""";
    }

    internal static ProcessStartInfo Command(string distro, string? directory) =>
        OperatingSystem.IsWindows()
            ? Prerequisites.Hidden("wsl.exe", ["-d", distro, "--exec", "bash", "-lic", Script(directory)])
            : Prerequisites.Hidden("bash", ["-lic", Script(directory)]);

    private static ClaudeUsageReport? Read(string distro, string? directory)
    {
        var (started, code, output) = Prerequisites.Run(Command(distro, directory), Timeout);
        if (output?.Contains("BOOSTER_USAGE_UNAVAILABLE", StringComparison.Ordinal) == true)
            throw new QuotaReadException(QuotaReadStatus.Unavailable);
        var report = started && code == 0 ? ParseReport(output) : null;
        if (report is { Session: null, Week: null, Fable: null, Credits: null })
            throw new QuotaReadException(QuotaReadStatus.Unavailable);
        if (report is null && output is not null && new[] { "/login", "not logged in", "authentication", "unauthorized" }
            .Any(word => output.Contains(word, StringComparison.OrdinalIgnoreCase)))
            throw new QuotaReadException(QuotaReadStatus.Authentication);
        return report;
    }

    internal static LimitWindow? Parse(string? output) => ParseReport(output)?.Fable;

    internal static ClaudeUsageReport? ParseReport(string? output)
    {
        if (output is null || output.Length > 256 * 1024) return null;
        LimitWindow? session = null, week = null, fable = null;
        LimitCredits? credits = null;
        foreach (var line in output.Split('\n', StringSplitOptions.TrimEntries))
        {
            if (!line.StartsWith('{')) continue;
            try
            {
                using var json = JsonDocument.Parse(line);
                var root = json.RootElement;
                if (String(root, "type") == "result" && String(root, "subtype") == "success" &&
                    Property(root, "is_error").ValueKind == JsonValueKind.False &&
                    Property(root, "num_turns") is { ValueKind: JsonValueKind.Number } turns &&
                    turns.TryGetInt32(out var count) && count == 0)
                    return new ClaudeUsageReport(fable, credits) { Session = session, Week = week };

                var rateLimits = Property(Property(root, "usage_report"), "rate_limits");
                var limits = Property(rateLimits, "limits");
                if (String(root, "type") != "assistant" || limits.ValueKind != JsonValueKind.Array) continue;
                credits = Credits(Property(rateLimits, "extra_usage")) ?? credits;
                foreach (var row in limits.EnumerateArray())
                {
                    var percent = Property(row, "percent");
                    if (percent.ValueKind != JsonValueKind.Number || !percent.TryGetDouble(out var used) ||
                        !double.IsFinite(used) || used is < 0 or > 100) continue;

                    var reset = Property(row, "resets_at");
                    DateTimeOffset? resetsAt = reset.ValueKind == JsonValueKind.String && reset.TryGetDateTimeOffset(out var parsed)
                        ? parsed : null;

                    var window = new LimitWindow(used, resetsAt);
                    switch (String(row, "kind"))
                    {
                        case "session":
                            if (session is null || used > session.UsedPercent) session = window;
                            break;
                        case "weekly_all":
                            if (week is null || used > week.UsedPercent) week = window;
                            break;
                        case "weekly_scoped":
                            var model = String(Property(Property(row, "scope"), "model"), "display_name")?.Trim();
                            if (model is not null && IsFableModel(model) && (fable is null || used > fable.UsedPercent))
                                fable = window;
                            break;
                    }
                }
            }
            catch (JsonException) { /* Login-shell banners may include text that starts with a brace. */ }
        }
        return null;
    }

    /// <summary>
    /// The account's usage credits (#428) from <c>extra_usage</c>: <c>is_enabled</c>, <c>monthly_limit</c> and <c>used_credits</c> in
    /// cents of <c>currency</c>. Enabled with room left under the cap means work goes on past a used-up window; enabled and spent, or
    /// disabled, means none. Null when the field is missing or unreadable.
    /// </summary>
    internal static LimitCredits? Credits(JsonElement extra)
    {
        if (extra.ValueKind != JsonValueKind.Object) return null;
        var enabled = Property(extra, "is_enabled").ValueKind;
        if (enabled == JsonValueKind.False) return new LimitCredits(false, false, null);
        if (enabled != JsonValueKind.True) return null;
        var used = Cents(Property(extra, "used_credits"));
        var cap = Cents(Property(extra, "monthly_limit"));
        var currency = String(extra, "currency")?.Trim().ToUpperInvariant();
        if (currency is null || !Currencies.All.Contains(currency)) currency = null;
        // No cap reported while enabled: credits without a known limit, so the balance stays unknown rather than guessed.
        if (cap is null) return new LimitCredits(true, false, null);
        var left = used is { } u ? u < cap : true;
        return new LimitCredits(left, false, null) { Used = used, Limit = cap, Currency = currency };
    }

    private static decimal? Cents(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDecimal(out var cents) && cents is >= 0 and < 1e11m ? cents / 100m : null;

    internal static bool IsFableModel(string model)
    {
        model = model.Trim();
        if (model.StartsWith("claude-", StringComparison.OrdinalIgnoreCase) ||
            model.StartsWith("claude ", StringComparison.OrdinalIgnoreCase))
            model = model[7..];
        const string family = "fable";
        return model.StartsWith(family, StringComparison.OrdinalIgnoreCase)
            && (model.Length == family.Length || model[family.Length] is '-' or ' ' or '[');
    }

    private static JsonElement Property(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? value : default;

    private static string? String(JsonElement element, string name) =>
        Property(element, name) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}
