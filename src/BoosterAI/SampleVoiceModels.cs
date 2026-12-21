namespace BoosterAI;

/// <summary>
/// --fake-voice-models (#719, screenshots only): invented download states so Settings shows the Remove buttons. KB-Whisper Base and
/// Small and the Swedish embedded voices NST and Alma count as downloaded (Alma, not chosen with the default gender, is listed for
/// removal only), Medium and the English voices as not; nothing is read, run or deleted.
/// </summary>
internal static class SampleVoiceModels
{
    internal static void Install()
    {
        VoiceServices.Runtime = new Runtime();
        EmbeddedSpeechServices.Speech = new Speech();
    }

    private sealed class Runtime : IVoiceRuntime
    {
        private readonly HashSet<string> _prepared = [VoiceSpeechModels.BaseId, VoiceSpeechModels.SmallId];
        public string ModelName => VoiceSpeechModels.Default.DisplayName;
        public bool IsPrepared => IsModelPrepared(VoiceSpeechModels.DefaultId);
        public bool IsModelPrepared(string modelId) => _prepared.Contains(VoiceSpeechModels.Find(modelId).Id);
        public VoiceModelStatus GetModelStatus(string modelId)
        {
            var spec = VoiceSpeechModels.Find(modelId);
            var prepared = IsModelPrepared(spec.Id);
            return new(spec.Id, prepared, true, prepared ? 0 : spec.TotalBytes, spec.TotalBytes);
        }
        public IReadOnlyList<VoiceInputDevice> GetInputDevices() => [new("sample-mic", "Example Microphone")];
        public IVoiceCapture CreateCapture() => throw new NotSupportedException();
        public IVoiceTranscriber CreateTranscriber(string wslDistro) => throw new NotSupportedException();
        public Task PrepareAsync(string wslDistro, IProgress<string>? progress, CancellationToken cancellation) => Task.CompletedTask;
        public Task<long> RemoveModelAsync(string modelId, CancellationToken cancellation) => Task.FromResult(0L);
    }

    private sealed class Speech : IEmbeddedSpeech
    {
        public bool IsPrepared(string voiceId) => voiceId is "sv" or "sv-female";
        public EmbeddedSpeechStatus GetStatus(string voiceId)
        {
            var voice = EmbeddedSpeechVoices.Find(voiceId) ?? EmbeddedSpeechVoices.Swedish;
            return new(voice.Id, IsPrepared(voice.Id), true, IsPrepared(voice.Id) ? 0 : voice.TotalBytes, voice.TotalBytes);
        }
        public Task PrepareAsync(string wslDistro, string language, IProgress<VoicePreparationProgress>? progress, CancellationToken cancellation) => Task.CompletedTask;
        public Task<SpeechResult> SpeakAsync(string wslDistro, string text, string language, int volume, CancellationToken cancellation) =>
            Task.FromResult(SpeechResult.Failed);
        public Task StopAsync() => Task.CompletedTask;
        public Task<long> RemoveAsync(string voiceId, CancellationToken cancellation) => Task.FromResult(0L);
    }
}
