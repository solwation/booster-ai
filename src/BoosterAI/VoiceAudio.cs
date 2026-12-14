using System.Runtime.ExceptionServices;

namespace BoosterAI;

/// <summary>Bounded PCM storage shared by native capture implementations. Never writes audio to disk.</summary>
internal sealed class VoiceAudioBuffer
{
    internal const int SampleRate = 16000;
    internal const int MaxSeconds = 120;
    internal const int MaxSamples = SampleRate * MaxSeconds;
    private readonly object gate = new();
    private readonly List<float> samples = new();
    private double level;
    internal double Level { get { lock (gate) return level; } }
    internal bool Full { get { lock (gate) return samples.Count >= MaxSamples; } }
    internal void Append(ReadOnlySpan<short> pcm)
    {
        lock (gate)
        {
            double sum = 0;
            var count = Math.Min(pcm.Length, MaxSamples - samples.Count);
            foreach (var value in pcm[..count])
            {
                var sample = value / 32768f;
                samples.Add(sample);
                sum += sample * sample;
            }
            level = count == 0 ? 0 : Math.Min(1, Math.Sqrt(sum / count) * 4);
        }
    }
    internal void End() { lock (gate) level = 0; }
    internal float[] Snapshot() { lock (gate) return samples.ToArray(); }
    internal static bool IsSilent(ReadOnlySpan<float> samples)
    {
        double energy = 0;
        foreach (var sample in samples)
        {
            if (!float.IsFinite(sample) || Math.Abs(sample) > 1)
                throw LocalVoiceRuntime.Error("voice.error.audio");
            energy += sample * sample;
        }
        return samples.Length < SampleRate / 5 || energy / samples.Length < 0.000001;
    }
    internal static VoiceInputDevice Select(IReadOnlyList<VoiceInputDevice> devices, string id) =>
        devices.FirstOrDefault(d => string.Equals(d.Id, id, StringComparison.Ordinal))
        ?? throw LocalVoiceRuntime.Error("voice.error.deviceMissing");
}

/// <summary>Native handles are owned and closed on the capture thread, including failed starts.</summary>
internal abstract class VoiceAudioCapture : IVoiceCapture
{
    protected readonly VoiceAudioBuffer Audio = new();
    private readonly CancellationTokenSource stop = new();
    private readonly TaskCompletionSource ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private Task? worker;
    private volatile Exception? failure;
    private bool disposed;
    public double Level => Audio.Level;
    public async Task StartAsync(string deviceId, CancellationToken cancellation)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (worker is not null) throw new InvalidOperationException();
        cancellation.ThrowIfCancellationRequested();
        worker = Task.Run(() =>
        {
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(stop.Token, cancellation);
            linked.CancelAfter(TimeSpan.FromSeconds(VoiceAudioBuffer.MaxSeconds));
            try { Capture(deviceId, linked.Token); }
            catch (OperationCanceledException) when (linked.IsCancellationRequested) { ready.TrySetCanceled(linked.Token); }
            catch (Exception ex) { failure = ex; ready.TrySetException(ex); }
            finally { Audio.End(); ready.TrySetCanceled(); }
        });
        try { await ready.Task.WaitAsync(cancellation).ConfigureAwait(false); }
        catch { stop.Cancel(); await worker.ConfigureAwait(false); throw; }
    }
    protected void Started() => ready.TrySetResult();
    protected abstract void Capture(string deviceId, CancellationToken cancellation);
    public float[] Snapshot()
    {
        if (failure is not null) ExceptionDispatchInfo.Capture(failure).Throw();
        return Audio.Snapshot();
    }
    public async Task<float[]> StopAsync(CancellationToken cancellation)
    {
        stop.Cancel();
        // Releasing a microphone is mandatory even if the caller cancelled.
        if (worker is not null) await worker.ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        return Snapshot();
    }
    public async ValueTask DisposeAsync()
    {
        if (disposed) return;
        disposed = true;
        stop.Cancel();
        if (worker is not null) await worker.ConfigureAwait(false);
        stop.Dispose();
    }
}
