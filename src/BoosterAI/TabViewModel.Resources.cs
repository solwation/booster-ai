namespace BoosterAI;

public sealed partial class TabViewModel
{
    internal ResourceHistory? ResourceHistory { get; private set; }

    /// <summary>The resource history range last chosen in any tab (#658), in minutes.</summary>
    internal int ResourceHistoryMinutes => _owner.ResourceHistoryMinutes;

    internal bool ApplyResourcePoll(CpuSample? sample, GpuReading? wholeWsl, DateTime measuredAt, DateTime now)
    {
        if (sample is not null && !Restarting)
        {
            ResourceHistory ??= new();
            var measuredGpu = wholeWsl ?? (sample.Gpu is { WholeWsl: false } own ? own : null);
            ResourceHistory.Add(new(measuredAt, sample.Share, sample.MemoryBytes, measuredGpu));
        }
        var active = Cpu.Update(sample, now);
        SetCpuLevel(Cpu.Level, Cpu.Smoothed, Cpu.MemoryBytes, Cpu.MemoryHigh, Cpu.GpuSmoothed, Cpu.GpuHigh, Cpu.GpuWholeWsl, measuredAt);
        return active;
    }

    /// <summary>Raised at every poll's resource reading (#352), also when the rounded figures did not change, so a live history gets a point per poll.</summary>
    public const string ResourceReading = nameof(ResourceReading);

    internal DateTime? ResourceReadingAt { get; private set; }

    internal double? ResourceCpuShare => _cpuShare;
    internal long? ResourceMemoryBytes => _memoryBytes;
    internal double? ResourceGpuShare => _gpuShare;
    internal bool ResourceGpuWholeWsl => _gpuWholeWsl;

    /// <summary>The busiest process of the last active reading, while the tab's CPU counts as active; null otherwise.</summary>
    internal CpuSample? ResourceBusiest => Cpu.Active ? Cpu.Busy : null;
}
