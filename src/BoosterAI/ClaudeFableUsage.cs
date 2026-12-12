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
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(17);
    private readonly Dictionary<(string Distro, string? Directory), (DateTimeOffset At, Task<ClaudeUsageReport?> Read, ClaudeUsageReport? Previous)> _cache = [];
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
            if (_cache.TryGetValue(key, out var cached) &&
                (!cached.Read.IsCompleted || now - cached.At < Interval))
                return cached.Read;

            var previous = cached.Read is { IsCompletedSuccessfully: true } ? cached.Read.Result : null;
            var task = Task.Run(() => read(distro, directory) is { } report ? report with { At = now } : null);
            _cache[key] = (now, task, previous);
            return task;
        }
    }

    internal LimitWindow? LastRead(string distro, string? directory) => LastReport(distro, directory)?.Fable;

    internal ClaudeUsageReport? LastReport(string distro, string? directory)
    {
        lock (_lock)
        {
            if (!_cache.TryGetValue((distro, directory), out var cached)) return null;
            if (!cached.Read.IsCompleted) return cached.Previous;
            return cached.Read.IsCompletedSuccessfully ? cached.Read.Result : null;
        }
    }

    internal static string Script(string? directory)
    {
        if (directory is not null && !Accounts.IsValidDirectory(directory))
            throw new ArgumentException("Invalid Claude account directory.", nameof(directory));

        var home = directory is null ? "" : $"export CLAUDE_CONFIG_DIR={Accounts.ShellPath(directory)} && test -d \"$CLAUDE_CONFIG_DIR\" && ";
        return $"cd /tmp && {home}exec timeout -k 2 12 claude --safe-mode --no-session-persistence --tools '' -p --output-format stream-json --verbose /usage";
    }

    internal static ProcessStartInfo Command(string distro, string? directory) =>
        OperatingSystem.IsWindows()
            ? Prerequisites.Hidden("wsl.exe", ["-d", distro, "--exec", "bash", "-lic", Script(directory)])
            : Prerequisites.Hidden("bash", ["-lic", Script(directory)]);

    private static ClaudeUsageReport? Read(string distro, string? directory)
    {
        var (started, code, output) = Prerequisites.Run(Command(distro, directory), Timeout);
        return started && code == 0 ? ParseReport(output) : null;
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
