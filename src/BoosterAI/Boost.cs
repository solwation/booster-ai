using System.Globalization;
using System.Text;
using System.Text.Json;

namespace BoosterAI;

/// <summary>The setting (AppConfig.Boost, #525): never, offer it on a heavy tab, or start it without asking.</summary>
public static class BoostMode
{
    public const string Off = "off", Suggest = "suggest", Auto = "auto";
    public static readonly string[] All = [Off, Suggest, Auto];

    /// <summary>An unknown or missing value reads as <see cref="Suggest"/>, the default.</summary>
    public static string Normalize(string? mode) => mode is Off or Auto ? mode : Suggest;
}

/// <summary>One entry of the Boost setting.</summary>
public sealed record BoostChoice(string Id)
{
    public string Label => Loc.Get("boost.mode." + Id);
}

/// <summary>One poll's view of a running tab for the boost (#525).</summary>
/// <param name="Heavy">The tab's processes work hard: see <see cref="BoostPolicy.Heavy"/>.</param>
/// <param name="Crowded">Processor time is short and others than this tab use it too: see <see cref="BoostPolicy.Crowded"/>.</param>
internal readonly record struct BoostReading(bool Heavy, bool Crowded);

/// <summary>Why a tab that works hard has no boost (#536), for its status tooltip. None: it has one, gets one soon, or does not work hard.</summary>
internal enum NoBoost { None, ProcessorFree, Alone, Paused, Full }

/// <summary>
/// When a boost is offered, starts and ends (#525). A higher priority only helps while processes compete, so an offer needs both a
/// heavy tab and a crowded machine, for a while; a boost lasts for <see cref="Least"/> and then ends when the tab
/// has been calm for a while, not at its first quiet poll.
/// One per tab; pure, the caller supplies the clock.
/// </summary>
internal sealed class BoostPolicy
{
    /// <summary>
    /// How much time as heavy on a crowded machine brings the offer (#536). It adds up: other time takes half of itself off, so a short
    /// dip does not start the count over (two test suites at once measured waits that come and go every few seconds).
    /// </summary>
    public static readonly TimeSpan OfferAfter = TimeSpan.FromSeconds(12);
    /// <summary>One poll counts at most this much, so a poll that comes late after a sleep is not proof of anything.</summary>
    private static readonly TimeSpan LongestPoll = TimeSpan.FromSeconds(8);
    /// <summary>How long the tab must be calm before its boost (once <see cref="Least"/> has passed) or an unanswered offer ends.</summary>
    public static readonly TimeSpan CalmAfter = TimeSpan.FromSeconds(45);
    /// <summary>The setting's default and limits (AppConfig.BoostMinutes, #529): how long a boost lasts at least, also for a calm tab.</summary>
    public const int DefaultMinutes = 15, MinMinutes = 1, MaxMinutes = 240;
    public static int Minutes(int minutes) => Math.Clamp(minutes, MinMinutes, MaxMinutes);
    /// <summary>No new offer for this long after "Not now", a boost the user stopped, or one that failed.</summary>
    public static readonly TimeSpan Pause = TimeSpan.FromMinutes(30);
    /// <summary>At most this many tabs at once: when everyone goes first, no one does.</summary>
    public const int MaxTabs = 2;
    /// <summary>
    /// The share of time in which some process waited for a processor (PSI, #536) from which the machine is crowded, and below which it no
    /// longer is. A light machine measured 0–1 %, two test suites on 16 cores 5–76 % while its processors were on average under half busy.
    /// </summary>
    public const double WaitingUp = 0.05, WaitingDown = 0.02;
    /// <summary>The same as a busy share of all processors, only for a kernel that does not measure waiting.</summary>
    public const double CrowdedUp = 0.75, CrowdedDown = 0.60;
    /// <summary>The cores that others than the tab must use: alone, it already has all it can get and only waits for itself.</summary>
    public const double OthersAtLeast = 0.5;
    /// <summary>The share of a core from which one busy program, such as a compiler with one thread, is hard work.</summary>
    public const double BusyCore = 0.8;

    internal enum Step { None, Offer, Withdraw, End }

    private DateTime? _lastAt, _calmSince, _startedAt;
    private TimeSpan _needed;
    private DateTime _pausedUntil = DateTime.MinValue;
    private bool _offered;

    /// <summary>How long a boost lasts at least; after that it goes on for as long as the tab works hard.</summary>
    public TimeSpan Least { get; set; } = TimeSpan.FromMinutes(DefaultMinutes);

    public bool Boosting => _startedAt is not null;
    public bool Paused(DateTime now) => now < _pausedUntil;

    /// <summary>Several cores (High), a whole busy core, or some work together with a lot of memory.</summary>
    public static bool Heavy(CpuLevel? level, bool memoryHigh, double share = 0) =>
        level == CpuLevel.High || level == CpuLevel.Medium && (memoryHigh || share >= BusyCore);

    /// <param name="waiting">The smoothed share of time in which a process waited for a processor; null where it is not measured.</param>
    /// <param name="busy">The machine's smoothed busy share (0 to 1).</param>
    public static bool Short(double? waiting, double busy, bool current) =>
        waiting is { } w ? w >= (current ? WaitingDown : WaitingUp) : busy >= (current ? CrowdedDown : CrowdedUp);

    /// <param name="tabShare">The tab's share of one core.</param>
    public static bool Others(double busy, double tabShare, int cores) => busy * Math.Max(1, cores) - tabShare >= OthersAtLeast;

    public static bool Crowded(double? waiting, double busy, double tabShare, int cores, bool current) =>
        Short(waiting, busy, current) && Others(busy, tabShare, cores);

    /// <summary>The share of the time between two scans in which a process waited; null without two readings.</summary>
    public static double? Waiting(CpuWait? before, CpuWait? now) =>
        before is { } b && now is { } n && n.At > b.At && n.Micros >= b.Micros ? Math.Clamp((n.Micros - b.Micros) / (n.At - b.At).TotalMicroseconds, 0, 1) : null;

    /// <summary>The machine's busy share between two scans; null without two readings.</summary>
    public static double? Busy(MachineCpu? before, MachineCpu? now) =>
        before is { } b && now is { } n && n.Total > b.Total ? Math.Clamp((n.Busy - b.Busy) / (double)(n.Total - b.Total), 0, 1) : null;

    public Step Update(BoostReading reading, DateTime now)
    {
        var passed = _lastAt is { } last && now > last ? now - last : TimeSpan.Zero;
        if (passed > LongestPoll) passed = LongestPoll;
        _lastAt = now;
        _calmSince = reading.Heavy ? null : _calmSince ?? now;
        var calm = _calmSince is { } calmSince && now - calmSince >= CalmAfter;
        if (_startedAt is { } started)
        {
            if (calm && now - started >= Least) { Stop(now, pause: false); return Step.End; }
            return Step.None;
        }
        if (_offered)
        {
            if (!calm) return Step.None;
            Reset();
            return Step.Withdraw;
        }
        if (Paused(now)) { _needed = TimeSpan.Zero; return Step.None; }
        if (!reading.Heavy || !reading.Crowded)
        {
            _needed = _needed > passed / 2 ? _needed - passed / 2 : TimeSpan.Zero;
            return Step.None;
        }
        _needed += passed;
        if (_needed < OfferAfter) return Step.None;
        _offered = true;
        return Step.Offer;
    }

    public void Start(DateTime now)
    {
        (_startedAt, _offered, _needed, _calmSince) = (now, false, TimeSpan.Zero, null);
    }

    /// <summary>The boost or the offer ended; <paramref name="pause"/> keeps the next offer away for <see cref="Pause"/>.</summary>
    public void Stop(DateTime now, bool pause)
    {
        Reset();
        if (pause) _pausedUntil = now + Pause;
    }

    private void Reset() => (_startedAt, _offered, _needed, _calmSince) = (null, false, TimeSpan.Zero, null);
}

/// <summary>A tab's shell as the boost names it: its PID and start time, so a reused PID is never touched.</summary>
internal readonly record struct BoostShell(int Pid, long StartTime)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Pid}:{StartTime}");

    public static BoostShell? Parse(string text) =>
        text.Split(':') is [var pid, var start] && int.TryParse(pid, NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p > 1
        && long.TryParse(start, NumberStyles.None, CultureInfo.InvariantCulture, out var s) ? new(p, s) : null;
}

/// <summary>
/// Sets the priorities (#525, Resources/boost.py). Raising one needs root, which WSL gives without a password (<c>wsl -u root</c>);
/// a Linux desktop does not, so the boost is offered on Windows only. The script is fixed and its arguments are numbers.
/// </summary>
internal static class BoostRunner
{
    internal const string Marker = "BOOSTERAI_BOOST=";
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(15);

    public static bool Available => OperatingSystem.IsWindows();

    internal static string[] Arguments(IEnumerable<BoostShell> boosted, IEnumerable<BoostShell> ended) =>
        [.. boosted.Select(s => "+" + s), .. ended.Select(s => "-" + s)];

    internal static string Script()
    {
        using var resource = typeof(BoostRunner).Assembly.GetManifestResourceStream("boost.py")!;
        using var reader = new StreamReader(resource);
        return reader.ReadToEnd();
    }

    internal static string[] WslArguments(string distro, string[] arguments)
    {
        // Base64 keeps the multiline script out of Windows quoting, as for the pane shell.
        var code = Convert.ToBase64String(Encoding.UTF8.GetBytes(Script()));
        return ["-d", distro, "-u", "root", "--exec", "/usr/bin/python3", "-I", "-c", $"exec(__import__('base64').b64decode('{code}'))", .. arguments];
    }

    /// <summary>The shells whose trees now have the boost; null when the priorities could not be set. Blocking: call it off the UI thread.</summary>
    public static IReadOnlySet<int>? Run(string distro, IReadOnlyList<BoostShell> boosted, IReadOnlyList<BoostShell> ended)
    {
        if (!Available) return null;
        var (started, code, output) = Prerequisites.Run(
            Prerequisites.Hidden(Path.Combine(Environment.SystemDirectory, "wsl.exe"), WslArguments(distro, Arguments(boosted, ended))), Limit);
        return started && code == 0 ? Parse(output) : null;
    }

    internal static IReadOnlySet<int>? Parse(string? output)
    {
        var line = (output ?? "").Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.StartsWith(Marker, StringComparison.Ordinal));
        if (line is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(line[Marker.Length..]);
            return doc.RootElement.GetProperty("boosted").EnumerateArray().Select(e => e.GetInt32()).ToHashSet();
        }
        catch (Exception e) when (e is JsonException or KeyNotFoundException or InvalidOperationException or FormatException) { return null; }
    }
}

/// <summary>
/// The boosted shells on disk (#525, boost-active next to config.json): written before a priority is raised and removed when every
/// boost has been taken back, so the next start can put right what a crash left.
/// </summary>
internal static class BoostRecord
{
    public const string FileName = "boost-active";

    public static void Write(string file, string distro, IEnumerable<BoostShell> shells) =>
        File.WriteAllText(file, string.Join('\n', shells.Select(s => s.ToString()).Prepend(distro)));

    public static (string Distro, IReadOnlyList<BoostShell> Shells)? Read(string file)
    {
        try
        {
            if (!File.Exists(file)) return null;
            var lines = File.ReadAllText(file).Split('\n');
            return lines[0].Length == 0 ? null : (lines[0], [.. lines.Skip(1).Select(BoostShell.Parse).OfType<BoostShell>()]);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return null; }
    }
}
