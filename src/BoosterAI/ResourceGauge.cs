namespace BoosterAI;

/// <summary>How one resource reads in the usage detail view (#352): the ring's fraction (null: unknown), the plain value and a note.</summary>
public sealed record GaugeReading(double? Fraction, string Value, string Note);

/// <summary>Maps a tab's measured resources (CpuActivity, TabGpu) to the usage detail view's ring fractions and texts (#352).</summary>
public static class ResourceGauges
{
    /// <summary>The ring is full at this resident size: a few times the heavy-memory line (<see cref="TabCpu.MemoryUp"/>, 3 GB).</summary>
    public const long MemoryScale = 8L << 30;

    /// <summary>Unknown is the word, never "0": no reading exists (tab not running, first poll, no GPU measure).</summary>
    public static string Unknown => Loc.Get("usage.detail.performance.unknown");

    /// <summary>
    /// CPU: <paramref name="share"/> is of one core (2.8 = 280 %). Number and ring say the same thing (#355): the share of all
    /// <paramref name="cores"/> (280 % on 16 cores is 18 %), the note gives the busy cores' worth in one-core percent.
    /// </summary>
    public static GaugeReading Cpu(double? share, int cores)
    {
        cores = Math.Max(1, cores);
        if (share is not { } s || s < 0) return new(null, Unknown, Loc.Get("usage.detail.performance.unknown.note"));
        var fraction = Math.Clamp(s / cores, 0, 1);
        var note = cores == 1 ? Loc.Get("usage.detail.performance.cpu.note.single")
            : Loc.Format("usage.detail.performance.cpu.note", Math.Round(s * 100), cores);
        return new(fraction, Loc.Format("usage.detail.performance.percent", Math.Round(fraction * 100)), note);
    }

    /// <summary>What the memory ring's full scale is measured against (#355): its size and where it comes from.</summary>
    public enum MemorySource { WslCap, WslDefault, Machine }

    /// <summary>The memory ring's scale: <paramref name="Bytes"/> is where the ring is full.</summary>
    public sealed record MemoryScaleInfo(long Bytes, MemorySource Source);

    /// <summary>
    /// The scale of the machine's (Linux) or WSL's (Windows: the .wslconfig cap, else WSL's default of half the RAM) memory, the same
    /// sources as the Settings memory page; null when the total cannot be read.
    /// </summary>
    public static MemoryScaleInfo? DetectMemoryScale()
    {
        try
        {
            var totalGb = WslOptimization.GetTotalMemoryGb();
            if (totalGb <= 0) return null;
            if (!OperatingSystem.IsWindows()) return new((long)totalGb << 30, MemorySource.Machine);
            return WslConfigFile.Load().MemoryGb is { } cap and > 0
                ? new((long)cap << 30, MemorySource.WslCap)
                : new((long)totalGb << 29, MemorySource.WslDefault);
        }
        catch { return null; }
    }

    /// <summary>
    /// Memory: the resident size of the tab's process tree in bytes; the ring is full at <paramref name="scale"/> when known, else at
    /// <see cref="MemoryScale"/> and the note says so.
    /// </summary>
    public static GaugeReading Memory(long? bytes, MemoryScaleInfo? scale = null)
    {
        if (bytes is not { } b || b < 0) return new(null, Unknown, Loc.Get("usage.detail.performance.unknown.note"));
        var full = scale is { Bytes: > 0 } ? scale.Bytes : MemoryScale;
        var note = Loc.Format(scale is { Bytes: > 0 } ? scale.Source switch
        {
            MemorySource.WslCap => "usage.detail.performance.memory.note.cap",
            MemorySource.WslDefault => "usage.detail.performance.memory.note.default",
            _ => "usage.detail.performance.memory.note.machine",
        } : "usage.detail.performance.memory.note", Loc.Number(full / (double)(1L << 30), "0.#"));
        return new(Math.Clamp(b / (double)full, 0, 1), Loc.Format("usage.detail.performance.gb", Loc.Number(b / (double)(1L << 30), "0.0")), note);
    }

    /// <summary>GPU: the share of the busiest engine; <paramref name="wholeWsl"/> says it is all of WSL's use, not the tab's own.</summary>
    public static GaugeReading Gpu(double? share, bool wholeWsl)
    {
        if (share is not { } s || s < 0) return new(null, Unknown, Loc.Get("usage.detail.performance.gpu.unknown"));
        return new(Math.Clamp(s, 0, 1), Loc.Format("usage.detail.performance.percent", Math.Round(s * 100)),
            Loc.Get(wholeWsl ? "usage.detail.performance.gpu.wsl" : "usage.detail.performance.gpu.own"));
    }
}

/// <summary>The lowest and highest reading of the last minutes (#534): shares for the gauge's marks, and the line under it; null marks without readings.</summary>
public sealed record GaugeRange(double? Low, double? High, string Text)
{
    /// <summary>How far back the marks look.</summary>
    public static readonly TimeSpan Span = TimeSpan.FromMinutes(5);

    /// <summary>From <paramref name="readings"/> (known ones, oldest first at <paramref name="oldest"/>); says the time that was really measured.</summary>
    public static GaugeRange Of(IReadOnlyList<GaugeReading> readings, DateTime oldest, DateTime now)
    {
        var known = readings.Where(r => r.Fraction is not null).ToList();
        if (known.Count == 0) return new(null, null, Loc.Get("usage.detail.performance.range.none"));
        var (low, high) = (known.MinBy(r => r.Fraction)!, known.MaxBy(r => r.Fraction)!);
        var minutes = Math.Clamp((int)Math.Ceiling((now - oldest).TotalMinutes - 0.05), 1, (int)Span.TotalMinutes);
        return new(low.Fraction, high.Fraction, Loc.Format("usage.detail.performance.range", minutes, low.Value, high.Value));
    }
}

/// <summary>One reading of a gauge's history (#479): when it was taken and its text with the unit, for the sparkline's hover.</summary>
public sealed record SparkReading(DateTime At, string Value);

/// <summary>
/// One ring gauge of the view (#352): a resource's name, colour token, current reading and its history while the view is open
/// (<see cref="Sparkline.Capacity"/> readings, null where unknown), and the processes that load it when that is known.
/// </summary>
public sealed class ResourceGauge(string key, string name, string brushKey) : Observable
{
    private GaugeReading _reading = new(null, "", "");
    private IReadOnlyList<double?> _history = [];
    private IReadOnlyList<SparkReading> _readings = [];
    private string _processes = "";
    private GaugeRange _range = new(null, null, "");
    private DateTime _readAt;
    private IReadOnlyList<BoostPeriod> _boostPeriods = [];

    public double? Low => _range.Low;
    public double? High => _range.High;
    public string RangeText => _range.Text;
    /// <summary>When the shown reading was taken (#534): the gauge marks every new one.</summary>
    public DateTime ReadAt { get => _readAt; private set => Set(ref _readAt, value); }

    public string Key { get; } = key;
    public string Name { get; } = name;
    public string BrushKey { get; } = brushKey;
    public double? Fraction => _reading.Fraction;
    public string Value => _reading.Value;
    public string Note => _reading.Note;
    public bool IsUnknown => _reading.Fraction is null;
    public IReadOnlyList<double?> History { get => _history; private set => Set(ref _history, value); }

    /// <summary>The time and value text of each <see cref="History"/> entry, in the same order (#479).</summary>
    public IReadOnlyList<SparkReading> HistoryReadings { get => _readings; private set => Set(ref _readings, value); }
    public IReadOnlyList<BoostPeriod> BoostPeriods { get => _boostPeriods; internal set => Set(ref _boostPeriods, value); }
    public string Processes { get => _processes; private set { if (Set(ref _processes, value)) Raise(nameof(HasProcesses)); } }
    public bool HasProcesses => _processes.Length > 0;
    public string AccessibleName => Loc.Format("usage.detail.performance.name", Name, Value + (Note.Length > 0 ? ", " + Note : "") + (RangeText.Length > 0 ? ". " + RangeText : ""));

    /// <summary>Takes a poll's reading (taken <paramref name="at"/>, now by default), appends it to the history and replaces the processes line.</summary>
    public void Update(GaugeReading reading, string processes, DateTime? at = null, GaugeRange? range = null)
    {
        _reading = reading;
        if (range is not null) _range = range;
        foreach (var n in new[] { nameof(Low), nameof(High), nameof(RangeText), nameof(Fraction), nameof(Value), nameof(Note), nameof(IsUnknown), nameof(AccessibleName) }) Raise(n);
        var skip = Math.Max(0, _history.Count + 1 - Sparkline.Capacity);
        // The readings first: the sparkline pairs them with the values when the values change.
        HistoryReadings = [.. _readings.Skip(skip), new SparkReading(at ?? DateTime.UtcNow, reading.Value)];
        History = [.. _history.Skip(skip), reading.Fraction];
        ReadAt = at ?? DateTime.UtcNow;
        Processes = processes;
    }
}
