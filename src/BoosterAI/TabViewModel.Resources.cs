namespace BoosterAI;

public sealed partial class TabViewModel
{
    /// <summary>Raised at every poll's resource reading (#352), also when the rounded figures did not change, so a live history gets a point per poll.</summary>
    public const string ResourceReading = nameof(ResourceReading);

    internal double? ResourceCpuShare => _cpuShare;
    internal long? ResourceMemoryBytes => _memoryBytes;
    internal double? ResourceGpuShare => _gpuShare;
    internal bool ResourceGpuWholeWsl => _gpuWholeWsl;

    /// <summary>The busiest process of the last active reading, while the tab's CPU counts as active; null otherwise.</summary>
    internal CpuSample? ResourceBusiest => Cpu.Active ? Cpu.Busy : null;
}
