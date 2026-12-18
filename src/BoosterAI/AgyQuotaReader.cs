using System.Diagnostics;
using System.Text.Json;

namespace BoosterAI;

/// <summary>Reads AGY's standalone account status command, without starting an agent conversation.</summary>
internal static class AgyQuotaReader
{
    // 1.5.31 is the first version verified to implement this command without a model turn. Do not send an
    // unrecognised positional argument to older CLIs. BOOSTERAI_AGY_HOME only overrides our snapshot file,
    // not AGY authentication: the CLI reads its own default account.
    internal const string Script = """
cd /tmp || exit 1
version=$(timeout -k 1 4 agy --version 2>/dev/null)
if [[ "$version" =~ ^1\.([0-9]+)\.([0-9]+)([[:space:]]|$) ]] && (( 10#${BASH_REMATCH[1]} > 5 || (10#${BASH_REMATCH[1]} == 5 && 10#${BASH_REMATCH[2]} >= 31) )); then
    exec timeout -k 2 12 agy usage --json
fi
printf '%s\n' BOOSTER_AGY_USAGE_UNAVAILABLE
""";

    internal static ProcessStartInfo Command(string distro) => OperatingSystem.IsWindows()
        ? Prerequisites.Hidden("wsl.exe", ["-d", distro, "--exec", "bash", "-lic", Script])
        : Prerequisites.Hidden("bash", ["-lic", Script]);

    internal static AccountLimits Read(string distro)
    {
        var at = DateTimeOffset.UtcNow;
        var (started, code, output) = Prerequisites.Run(Command(distro), TimeSpan.FromSeconds(25));
        if (output?.Contains("BOOSTER_AGY_USAGE_UNAVAILABLE", StringComparison.Ordinal) == true)
            return AccountLimits.Unknown with { RefreshStatus = QuotaReadStatus.Unavailable };
        return started && code == 0 ? Parse(output, at)
            : AccountLimits.Unknown with { RefreshStatus = QuotaReadStatus.Failed };
    }

    internal static AccountLimits Parse(string? output, DateTimeOffset at)
    {
        if (output is null || output.Length > 256 * 1024) return Failed;
        // Login shells can print a banner. The command's JSON object can span multiple lines.
        var start = output.IndexOf('{');
        if (start < 0) return Failed;
        try
        {
            using var document = JsonDocument.Parse(output[start..]);
            var root = document.RootElement;
            var command = Property(root, "command");
            if (String(command, "name") != "usage" || !Zero(Property(root, "num_turns")) ||
                !Zero(Property(Property(root, "usage"), "total_tokens"))) return Failed;
            var groups = Property(Property(command, "data"), "groups");
            if (groups.ValueKind != JsonValueKind.Array) return Failed;
            LimitWindow? session = null, week = null;
            foreach (var group in groups.EnumerateArray())
            {
                var buckets = Property(group, "buckets");
                if (buckets.ValueKind != JsonValueKind.Array) continue;
                foreach (var bucket in buckets.EnumerateArray())
                {
                    if (Property(bucket, "disabled").ValueKind == JsonValueKind.True) continue;
                    var remaining = Property(bucket, "remaining_fraction");
                    if (remaining.ValueKind != JsonValueKind.Number || !remaining.TryGetDouble(out var fraction) ||
                        !double.IsFinite(fraction) || fraction is < 0 or > 1) continue;
                    var reset = Property(bucket, "reset_time");
                    var window = new LimitWindow(Math.Round((1 - fraction) * 100, 2),
                        reset.ValueKind == JsonValueKind.String && reset.TryGetDateTimeOffset(out var time) ? time : null);
                    switch (String(bucket, "window"))
                    {
                        case "5h": session = MostUsed(session, window with { Minutes = 300 }); break;
                        case "weekly": week = MostUsed(week, window with { Minutes = 10080 }); break;
                    }
                }
            }
            if (session is null && week is null)
                return AccountLimits.Unknown with { RefreshStatus = QuotaReadStatus.Unavailable };
            return new AccountLimits(session, week, null, at) { RefreshStatus = QuotaReadStatus.Current };
        }
        catch (JsonException) { return Failed; }
    }

    private static AccountLimits Failed => AccountLimits.Unknown with { RefreshStatus = QuotaReadStatus.Failed };
    private static LimitWindow MostUsed(LimitWindow? previous, LimitWindow next) =>
        previous is null || next.UsedPercent > previous.UsedPercent || next.UsedPercent == previous.UsedPercent &&
        next.ResetsAt is { } reset && (previous.ResetsAt is null || reset < previous.ResetsAt) ? next : previous;

    private static bool Zero(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var n) && n == 0;
    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;
    private static string? String(JsonElement value, string name) =>
        Property(value, name) is { ValueKind: JsonValueKind.String } property ? property.GetString() : null;
}
