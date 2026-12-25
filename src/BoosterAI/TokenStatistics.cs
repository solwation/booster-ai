using System.Text.Json;

namespace BoosterAI;

internal enum TokenReportState { Available, Partial, Shared, Unavailable, Unsupported }

/// <summary>One observed response, with cached input included once. The tab index is a current directory match.</summary>
internal sealed record TokenReading(DateTimeOffset At, string? Model, int? Tab, long Input, long Output)
{
    public long Total => Input + Output;
}

internal sealed record TokenReport(TokenReportState State, IReadOnlyList<TokenReading> Readings)
{
    public static TokenReport Without(TokenReportState state) => new(state, []);
}

internal sealed record TokenTab(string Name, string Directory);

/// <summary>Read only the selected account's response metadata in its Linux or WSL environment.</summary>
internal static class TokenStatistics
{
    private const string Marker = "BOOSTER_TOKEN_STATS=";
    private const int MaxRows = 40_000;
    private const long MaxComponent = 3_000_000_000_000;
    // Allow for a local calendar day that is longer than 24 hours.
    internal static readonly TimeSpan Keep = TimeSpan.FromDays(15);
    internal static readonly TimeSpan Timeout = TimeSpan.FromSeconds(13);
    internal static bool Supports(string agent) => agent is "claude" or "codex";

    private static readonly Lazy<string> Reader = new(() =>
    {
        using var stream = typeof(TokenStatistics).Assembly.GetManifestResourceStream("usage-statistics.py")!;
        using var text = new StreamReader(stream);
        return text.ReadToEnd();
    });

    internal static TokenReport Read(string distro, string agent, string directory,
        IReadOnlyList<string> otherDirectories, IReadOnlyList<TokenTab> tabs, DateTimeOffset now, DateTimeOffset? since = null)
    {
        if (!Supports(agent)) return TokenReport.Without(TokenReportState.Unsupported);
        if (directory.Length > 0 && !Accounts.IsValidDirectory(directory)) return TokenReport.Without(TokenReportState.Unavailable);
        var paths = tabs.Select(t => t.Directory).ToArray();
        if (paths.Sum(path => (long)path.Length) > 12_000) paths = []; // Unmatched is safer than dropping possibly ambiguous candidates.
        var request = SerializeRequest(agent, directory, otherDirectories, paths, now, since);
        if (request.Length > 48_000) return TokenReport.Without(TokenReportState.Unavailable);
        var script = $"timeout -k 1 11 python3 - {Launcher.Quote(Convert.ToBase64String(request))} <<'PY'\n{Reader.Value}\nPY";
        if (OperatingSystem.IsWindows() && script.Length > 24_000) return TokenReport.Without(TokenReportState.Unavailable);
        var command = OperatingSystem.IsWindows()
            ? Prerequisites.Hidden("wsl.exe", ["-d", distro, "--exec", "bash", "-lic", script])
            : Prerequisites.Hidden("bash", ["-lic", script]);
        var (started, exitCode, output) = Prerequisites.Run(command, Timeout);
        return started && exitCode == 0 ? Parse(output, paths.Length, now) : TokenReport.Without(TokenReportState.Unavailable);
    }

    // Published builds disable reflection-based JSON serialization when trimming.
    internal static byte[] SerializeRequest(string agent, string directory, IReadOnlyList<string> otherDirectories,
        IReadOnlyList<string> paths, DateTimeOffset now, DateTimeOffset? since = null)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("agent", agent);
            writer.WriteString("directory", directory);
            writer.WriteStartArray("otherDirectories");
            foreach (var other in otherDirectories.Where(d => d.Length == 0 || Accounts.IsValidDirectory(d)))
                writer.WriteStringValue(other);
            writer.WriteEndArray();
            writer.WriteStartArray("tabPaths");
            foreach (var path in paths) writer.WriteStringValue(path);
            writer.WriteEndArray();
            writer.WriteNumber("since", (since ?? now - Keep).ToUnixTimeMilliseconds());
            writer.WriteNumber("until", now.ToUnixTimeMilliseconds());
            writer.WriteEndObject();
        }
        return buffer.ToArray();
    }

    internal static TokenReport Parse(string? output, int tabCount, DateTimeOffset now)
    {
        // Startup output may precede the marker. Only accept this process's bounded projection.
        if (output is null || output.Length > 10_000_000) return TokenReport.Without(TokenReportState.Unavailable);
        using var lines = new StringReader(output);
        string? found = null;
        while (lines.ReadLine() is { } line)
            if (line.StartsWith(Marker, StringComparison.Ordinal)) found = line;
        if (found is null) return TokenReport.Without(TokenReportState.Unavailable);
        try
        {
            using var json = JsonDocument.Parse(found.AsMemory(Marker.Length));
            var root = json.RootElement;
            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("state", out var status) || status.ValueKind != JsonValueKind.String)
                return TokenReport.Without(TokenReportState.Unavailable);
            var state = status.GetString() switch
            {
                "ok" => TokenReportState.Available,
                "partial" => TokenReportState.Partial,
                "shared" => TokenReportState.Shared,
                _ => TokenReportState.Unavailable,
            };
            if (state is TokenReportState.Unavailable or TokenReportState.Shared) return TokenReport.Without(state);
            if (!root.TryGetProperty("rows", out var rows) || rows.ValueKind != JsonValueKind.Array || rows.GetArrayLength() > MaxRows)
                return TokenReport.Without(TokenReportState.Unavailable);
            var readings = new List<TokenReading>(rows.GetArrayLength());
            var since = (now - Keep).ToUnixTimeMilliseconds();
            var until = now.ToUnixTimeMilliseconds();
            foreach (var row in rows.EnumerateArray())
            {
                if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() != 5
                    || Integer(row[0]) is not { } at || at < since || at > until
                    || Integer(row[3]) is not { } input || input < 0 || input > MaxComponent
                    || Integer(row[4]) is not { } added || added < 0 || added > MaxComponent || input + added == 0)
                {
                    state = TokenReportState.Partial;
                    continue;
                }
                var model = row[1].ValueKind == JsonValueKind.String ? row[1].GetString() : null;
                if (model is not null && (model.Length > 120 || model.Length == 0 || model.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)))) model = null;
                var tab = Integer(row[2]);
                readings.Add(new(DateTimeOffset.FromUnixTimeMilliseconds(at), model, tab >= 0 && tab < tabCount ? (int?)tab : null, input, added));
            }
            return new(state, readings);
        }
        catch (JsonException) { return TokenReport.Without(TokenReportState.Unavailable); }
    }

    private static long? Integer(JsonElement value) => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) ? number : null;
}
