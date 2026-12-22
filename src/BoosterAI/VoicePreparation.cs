namespace BoosterAI;

internal enum VoicePreparationStage { Checking, Dependencies, Model, Verifying, Ready }

/// <summary>Progress describes the current stage/file, never an invented whole-install percentage.</summary>
internal sealed record VoicePreparationProgress(VoicePreparationStage Stage, string? File = null,
    long? DownloadedBytes = null, long? TotalBytes = null, string? Message = null)
{
    public double? Percent => DownloadedBytes is >= 0 && TotalBytes is > 0 && DownloadedBytes <= TotalBytes
        ? 100d * DownloadedBytes.Value / TotalBytes.Value : null;
    public bool IsIndeterminate => Percent is null;
    public string StatusText => Message ?? Loc.Get(Stage switch
    {
        VoicePreparationStage.Checking => "voice.prepare.checking",
        VoicePreparationStage.Dependencies => "voice.prepare.dependencies",
        VoicePreparationStage.Model => "voice.prepare.model",
        VoicePreparationStage.Verifying => "voice.prepare.verifying",
        _ => "voice.prepare.ready",
    });
    /// <summary>
    /// The same stages while an embedded read-aloud voice downloads (#721): they name <paramref name="voice"/> and its engine,
    /// never the dictation model KB-Whisper.
    /// </summary>
    public string SpeechStatusText(string voice) => Loc.Format(Stage switch
    {
        VoicePreparationStage.Checking => "voice.prepare.checking",
        VoicePreparationStage.Dependencies => "assistant.speech.embedded.prepare.dependencies",
        VoicePreparationStage.Model => "assistant.speech.embedded.prepare.model",
        VoicePreparationStage.Verifying => "assistant.speech.embedded.prepare.verifying",
        _ => "assistant.speech.embedded.prepare.ready",
    }, voice);
    private static string Bytes(long value) => value < 1024 ? $"{value} B" : value < 1048576
        ? $"{value / 1024d:0.0} KiB" : $"{value / 1048576d:0.0} MiB";
    public string DetailText
    {
        get
        {
            var bytes = DownloadedBytes is >= 0 ? Bytes(DownloadedBytes.Value) : "";
            if (Percent is { } percent) bytes = $"{percent:0}% · {bytes} / {Bytes(TotalBytes!.Value)}";
            return string.Join(" · ", new[] { File, bytes }.Where(s => !string.IsNullOrEmpty(s)));
        }
    }
}

/// <summary>Adapts legacy runtimes without posting callbacks after their operation has completed.</summary>
internal sealed class VoiceProgressReporter<T>(Action<T> report) : IProgress<T>
{
    public void Report(T value) => report(value);
}
