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

    /// <summary>CPU: <paramref name="share"/> is of one core (2.8 = 280 %); the ring shows the share of all <paramref name="cores"/>.</summary>
    public static GaugeReading Cpu(double? share, int cores)
    {
        cores = Math.Max(1, cores);
        if (share is not { } s || s < 0) return new(null, Unknown, Loc.Get("usage.detail.performance.unknown.note"));
        return new(Math.Clamp(s / cores, 0, 1), Loc.Format("usage.detail.performance.percent", Math.Round(s * 100)),
            Loc.Format("usage.detail.performance.cpu.note", cores));
    }

    /// <summary>Memory: the resident size of the tab's process tree in bytes; the ring is full at <see cref="MemoryScale"/>.</summary>
    public static GaugeReading Memory(long? bytes)
    {
        if (bytes is not { } b || b < 0) return new(null, Unknown, Loc.Get("usage.detail.performance.unknown.note"));
        return new(Math.Clamp(b / (double)MemoryScale, 0, 1), Loc.Format("usage.detail.performance.gb", Loc.Number(b / (double)(1L << 30), "0.0")),
            Loc.Format("usage.detail.performance.memory.note", MemoryScale >> 30));
    }

    /// <summary>GPU: the share of the busiest engine; <paramref name="wholeWsl"/> says it is all of WSL's use, not the tab's own.</summary>
    public static GaugeReading Gpu(double? share, bool wholeWsl)
    {
        if (share is not { } s || s < 0) return new(null, Unknown, Loc.Get("usage.detail.performance.gpu.unknown"));
        return new(Math.Clamp(s, 0, 1), Loc.Format("usage.detail.performance.percent", Math.Round(s * 100)),
            Loc.Get(wholeWsl ? "usage.detail.performance.gpu.wsl" : "usage.detail.performance.gpu.own"));
    }
}

/// <summary>
/// One ring gauge of the view (#352): a resource's name, colour token, current reading and its history while the view is open
/// (<see cref="Sparkline.Capacity"/> readings, null where unknown), and the processes that load it when that is known.
/// </summary>
public sealed class ResourceGauge(string key, string name, string brushKey) : Observable
{
    private GaugeReading _reading = new(null, "", "");
    private IReadOnlyList<double?> _history = [];
    private string _processes = "";

    public string Key { get; } = key;
    public string Name { get; } = name;
    public string BrushKey { get; } = brushKey;
    public double? Fraction => _reading.Fraction;
    public string Value => _reading.Value;
    public string Note => _reading.Note;
    public bool IsUnknown => _reading.Fraction is null;
    public IReadOnlyList<double?> History { get => _history; private set => Set(ref _history, value); }
    public string Processes { get => _processes; private set { if (Set(ref _processes, value)) Raise(nameof(HasProcesses)); } }
    public bool HasProcesses => _processes.Length > 0;
    public string AccessibleName => Loc.Format("usage.detail.performance.name", Name, Value + (Note.Length > 0 ? ", " + Note : ""));

    /// <summary>Takes a poll's reading, appends it to the history and replaces the processes line.</summary>
    public void Update(GaugeReading reading, string processes)
    {
        _reading = reading;
        foreach (var n in new[] { nameof(Fraction), nameof(Value), nameof(Note), nameof(IsUnknown), nameof(AccessibleName) }) Raise(n);
        History = [.. _history.Skip(Math.Max(0, _history.Count + 1 - Sparkline.Capacity)), reading.Fraction];
        Processes = processes;
    }
}
