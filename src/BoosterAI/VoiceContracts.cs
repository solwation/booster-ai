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

/// <summary>Local availability and remaining download size for one selectable speech model (#605).</summary>
internal sealed record VoiceModelStatus(string ModelId, bool IsPrepared, bool DependenciesReady, long RemainingModelBytes, long TotalModelBytes)
{
    internal bool NeedsModelDownload => RemainingModelBytes > 0;
    internal bool NeedsDownload => !IsPrepared;
}

/// <summary>Downloads are explicit. Inference uses only local model files and never opens a microphone itself.</summary>
internal interface IVoiceRuntime
{
    string ModelName { get; }
    bool IsPrepared { get; }
    string SelectedModelId => VoiceSpeechModels.DefaultId;
    bool IsModelPrepared(string modelId) => IsPrepared;
    VoiceModelStatus GetModelStatus(string modelId)
    {
        var spec = VoiceSpeechModels.Find(modelId);
        var prepared = IsModelPrepared(spec.Id);
        return new(spec.Id, prepared, prepared, prepared ? 0 : spec.TotalBytes, spec.TotalBytes);
    }
    IReadOnlyList<VoiceInputDevice> GetInputDevices();
    IVoiceCapture CreateCapture();
    IVoiceTranscriber CreateTranscriber(string wslDistro);
    IVoiceTranscriber CreateTranscriber(string wslDistro, string modelId) => CreateTranscriber(wslDistro);
    /// <summary>Optional local-only warmup. Disabling releases the model after its last foreground lease.</summary>
    Task ConfigureWarmupAsync(string wslDistro, bool enabled) => Task.CompletedTask;
    Task ConfigureWarmupAsync(string wslDistro, bool enabled, string modelId) => ConfigureWarmupAsync(wslDistro, enabled);
    /// <summary>End the app lifetime, cancel all leases and await process cleanup.</summary>
    Task StopWarmupAsync() => Task.CompletedTask;
    Task PrepareAsync(string wslDistro, IProgress<string>? progress, CancellationToken cancellation);
    Task PrepareDetailedAsync(string wslDistro, IProgress<VoicePreparationProgress>? progress, CancellationToken cancellation) =>
        PrepareAsync(wslDistro, progress is null ? null : new VoiceProgressReporter<string>(text =>
            progress.Report(new(VoicePreparationStage.Checking, Message: text))), cancellation);
    Task PrepareDetailedAsync(string wslDistro, string modelId, IProgress<VoicePreparationProgress>? progress, CancellationToken cancellation) =>
        PrepareDetailedAsync(wslDistro, progress, cancellation);
    /// <summary>
    /// Removes one downloaded model's own files (#719) and returns the bytes freed; refuses while a preparation runs. Runtimes that
    /// download nothing have nothing to remove.
    /// </summary>
    Task<long> RemoveModelAsync(string modelId, CancellationToken cancellation) => Task.FromException<long>(new NotSupportedException());
}

/// <summary>
/// The selected rewrite agent runs separately from the recipient's session. <paramref name="Context"/> is optional background
/// about the recipient tab (#567, <see cref="VoiceContext"/>): only for names, terms and references, never something to answer.
/// </summary>
/// <remarks>
/// The clarifying dialogue (#568): <paramref name="QuestionsLeft"/> is how many more questions the correction may ask (0: none),
/// and <paramref name="History"/> holds the questions it asked earlier with the user's answers, oldest first. With either, the
/// agent answers in the structured form that <see cref="VoicePromptRefiner.Parse"/> reads.
/// A spoken correction (#572): with <paramref name="Correction"/>, <paramref name="Text"/> is the earlier prompt and the agent
/// applies the correction to it, changing only what the correction concerns, and returns the full corrected prompt.
/// </remarks>
internal sealed record VoiceRewriteRequest(string Text, string Agent, string Model, string AccountDirectory, string WslDistro, string Context = "",
    int QuestionsLeft = 0, IReadOnlyList<VoiceExchange>? History = null, string Correction = "", string Effort = Catalog.StandardEffort)
{
    internal bool IsCorrection => Correction.Length > 0;
    internal bool IsDialogue => QuestionsLeft > 0 || History is { Count: > 0 };
}

/// <summary>One clarifying question from the correction and the user's answer to it (#568).</summary>
internal sealed record VoiceExchange(string Question, string Answer);

/// <summary>
/// The correction's answer (#568): a corrected prompt, one short question, or the request's text left unchanged when a
/// dialogue reply was malformed or asked past the limit (#581).
/// </summary>
internal sealed record VoiceRewriteResult(string Text, string Question = "", bool IsUnchanged = false)
{
    internal bool IsQuestion => Question.Length > 0;
    internal static VoiceRewriteResult Prompt(string text) => new(text);
    internal static VoiceRewriteResult Ask(string question) => new("", question);
    internal static VoiceRewriteResult Unchanged(string text) => new(text, IsUnchanged: true);
}

internal interface IVoicePromptRefiner
{
    Task<VoiceRewriteResult> RewriteAsync(VoiceRewriteRequest request, CancellationToken cancellation);
}

/// <summary>Composition point for the desktop runtime and deterministic UI tests.</summary>
internal static class VoiceServices
{
    internal static IVoiceRuntime? Runtime { get; set; } = new LocalVoiceRuntime();
    internal static IVoicePromptRefiner? Refiner { get; set; } = new VoicePromptRefiner();
}
