namespace BoosterAI;

/// <summary>A host microphone. The stable ID is persisted; a missing selected device is never replaced silently.</summary>
internal sealed record VoiceInputDevice(string Id, string Name);

/// <summary>One recording at 16 kHz, mono, normalized Float32 PCM. Snapshots do not end capture.</summary>
internal interface IVoiceCapture : IAsyncDisposable
{
    Task StartAsync(string deviceId, CancellationToken cancellation);
    float[] Snapshot();
    double Level { get; }
    Task<float[]> StopAsync(CancellationToken cancellation);
}

/// <summary>A lease on the local model; disposal releases this caller without evicting an app-owned warm model.</summary>
internal interface IVoiceTranscriber : IAsyncDisposable
{
    Task WarmAsync(CancellationToken cancellation) => Task.CompletedTask;
    Task<string> TranscribeAsync(float[] samples, CancellationToken cancellation);
}

/// <summary>Downloads are explicit. Inference uses only local model files and never opens a microphone itself.</summary>
internal interface IVoiceRuntime
{
    string ModelName { get; }
    bool IsPrepared { get; }
    IReadOnlyList<VoiceInputDevice> GetInputDevices();
    IVoiceCapture CreateCapture();
    IVoiceTranscriber CreateTranscriber(string wslDistro);
    /// <summary>Optional local-only warmup. Disabling releases the model after its last foreground lease.</summary>
    Task ConfigureWarmupAsync(string wslDistro, bool enabled) => Task.CompletedTask;
    /// <summary>End the app lifetime, cancel all leases and await process cleanup.</summary>
    Task StopWarmupAsync() => Task.CompletedTask;
    Task PrepareAsync(string wslDistro, IProgress<string>? progress, CancellationToken cancellation);
    Task PrepareDetailedAsync(string wslDistro, IProgress<VoicePreparationProgress>? progress, CancellationToken cancellation) =>
        PrepareAsync(wslDistro, progress is null ? null : new VoiceProgressReporter<string>(text =>
            progress.Report(new(VoicePreparationStage.Checking, Message: text))), cancellation);
}

/// <summary>
/// The selected rewrite agent runs separately from the recipient's session. <paramref name="Context"/> is optional background
/// about the recipient tab (#567, <see cref="VoiceContext"/>): only for names, terms and references, never something to answer.
/// </summary>
internal sealed record VoiceRewriteRequest(string Text, string Agent, string Model, string AccountDirectory, string WslDistro, string Context = "");

internal interface IVoicePromptRefiner
{
    Task<string> RewriteAsync(VoiceRewriteRequest request, CancellationToken cancellation);
}

/// <summary>Composition point for the desktop runtime and deterministic UI tests.</summary>
internal static class VoiceServices
{
    internal static IVoiceRuntime? Runtime { get; set; } = new LocalVoiceRuntime();
    internal static IVoicePromptRefiner? Refiner { get; set; } = new VoicePromptRefiner();
}
